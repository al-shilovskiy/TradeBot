// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: BalanceManager.cs
// Version: 1.4.0
// Description: Модуль балансировки портфеля.
//              - Атомарные операции через TryExecuteBatch
//              - Реальные комиссии из конфига (exchangeFees)
//              - Отложенные ордера (опционально, через enablePendingRebalance)
//              - Поддержка виртуальных балансов
// ============================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TradeBot.Core;

public class BalanceManager
{
    private readonly IExchangeExecutor _executor;
    private readonly ExecutionBot _executionBot;
    private readonly MarketDataEngine _engine;
    private readonly BotConfig _config;
    private readonly RebalanceConfig _rebalanceConfig;
    private readonly VirtualBalanceManager _virtualBalanceManager;
    private readonly bool _useVirtualBalances;

    private bool _isRebalancing = false;
    private DateTime _lastRebalanceTime = DateTime.MinValue;
    private readonly object _rebalanceLock = new object();

    private BalanceSessionStatistics _sessionStats;
    private readonly string _balanceLogPath;
    private readonly bool _logBalancesToFile;

    // Отложенные ордера на балансировку
    private readonly List<PendingRebalanceOrder> _pendingOrders = new();
    private readonly object _pendingOrdersLock = new object();

    public BalanceManager(
        IExchangeExecutor executor,
        ExecutionBot executionBot,
        MarketDataEngine engine,
        BotConfig config,
        VirtualBalanceManager virtualBalanceManager = null)
    {
        _executor = executor;
        _executionBot = executionBot;
        _engine = engine;
        _config = config;
        _rebalanceConfig = config.Rebalance ?? new RebalanceConfig();
        _virtualBalanceManager = virtualBalanceManager;
        _useVirtualBalances = virtualBalanceManager != null && config.VirtualBalances?.Enabled == true;

        _sessionStats = new BalanceSessionStatistics();
        _logBalancesToFile = _rebalanceConfig.LogBalancesToFile;
        if (_logBalancesToFile)
        {
            string outputDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, config.OutputFolder);
            Directory.CreateDirectory(outputDir);
            _balanceLogPath = Path.Combine(outputDir, "balance_statistics.json");
        }
    }

    // =====================================================================
    // ПУБЛИЧНЫЙ API
    // =====================================================================

    public async Task StartAsync(CancellationToken ct)
    {
        if (!_rebalanceConfig.Enabled)
        {
            ConsoleLogger.Info("[BalanceManager] Модуль балансировки отключён в конфиге.");
            return;
        }

        var mode = _useVirtualBalances ? "ВИРТУАЛЬНЫЙ" : "РЕАЛЬНЫЙ";
        ConsoleLogger.Info($"[BalanceManager] Запущен в {mode} режиме. Интервал проверки: {_rebalanceConfig.CheckIntervalMinutes} мин.");
        ConsoleLogger.Info($"[BalanceManager] Порог дисбаланса: {_rebalanceConfig.DisbalanceThresholdPct}%, критический: {_rebalanceConfig.CriticalThresholdPct}%");
        ConsoleLogger.Info($"[BalanceManager] Мин. USDT: {_rebalanceConfig.MinUsdtBalance}, макс. USDT: {_rebalanceConfig.MaxUsdtBalance}");
        ConsoleLogger.Info($"[BalanceManager] Мин. баланс монеты: ${_rebalanceConfig.MinBalancePerCoinUsd}");

        if (_rebalanceConfig.MinProfitForRebalancePct > 0)
        {
            ConsoleLogger.Info($"[BalanceManager] Мин. прибыль для ребаланса: {_rebalanceConfig.MinProfitForRebalancePct}%");
        }

        var pendingStatus = _rebalanceConfig.EnablePendingRebalance ? "ВКЛЮЧЕНЫ" : "ВЫКЛЮЧЕНЫ";
        ConsoleLogger.Info($"[BalanceManager] Отложенные ордера: {pendingStatus}");

        // Логируем реальные комиссии
        if (_config.ExchangeFees != null && _config.ExchangeFees.Count > 0)
        {
            foreach (var kvp in _config.ExchangeFees)
            {
                ConsoleLogger.Info($"[BalanceManager] Комиссии {kvp.Key}: maker={kvp.Value.Maker * 100:F3}%, taker={kvp.Value.Taker * 100:F3}%");
            }
        }

        await TakeSnapshotAsync("START");

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct);

                // Проверяем отложенные ордера только если они включены
                if (_rebalanceConfig.EnablePendingRebalance)
                {
                    await CheckPendingOrdersAsync();
                }

                // Периодическая проверка балансов
                if ((DateTime.UtcNow - _lastRebalanceTime).TotalMinutes >= _rebalanceConfig.CheckIntervalMinutes)
                {
                    await CheckAndRebalanceAsync();
                }
            }
        }
        catch (OperationCanceledException)
        {
            ConsoleLogger.Info("[BalanceManager] Остановлен.");
        }
    }

    public async Task<bool> CheckFundsAsync(string exchange, string symbol, decimal requiredUsd)
    {
        if (!_rebalanceConfig.Enabled) return true;

        var balances = await GetBalancesAsync(exchange);
        if (balances == null || balances.Count == 0) return true;

        if (balances.TryGetValue("USDT", out var usdtBalance) && usdtBalance < _rebalanceConfig.MinUsdtBalance)
        {
            ConsoleLogger.Warning($"[BalanceManager] {exchange}: недостаточно USDT ({usdtBalance:F2} < {_rebalanceConfig.MinUsdtBalance}). Сделка {symbol} пропущена.");
            RequestRebalance(exchange);
            return false;
        }

        return true;
    }

    public async Task<bool> CheckCoinBalanceAsync(string exchange, string symbol, decimal requiredQty)
    {
        if (!_rebalanceConfig.Enabled) return true;

        var balances = await GetBalancesAsync(exchange);
        if (balances == null || balances.Count == 0) return true;

        if (!balances.TryGetValue(symbol, out var coinBalance))
        {
            ConsoleLogger.Warning($"[BalanceManager] {exchange}: монета {symbol} отсутствует. Сделка пропущена.");
            RequestRebalance(exchange);
            return false;
        }

        if (coinBalance < requiredQty)
        {
            ConsoleLogger.Warning($"[BalanceManager] {exchange}: недостаточно {symbol} ({coinBalance:F6} < {requiredQty:F6}). Сделка пропущена.");
            RequestRebalance(exchange);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Обновление виртуальных балансов после успешной сделки.
    /// Использует атомарную операцию TryExecuteBatch для предотвращения отрицательных балансов.
    /// </summary>
    public async void UpdateBalancesAfterTrade(string buyExchange, string sellExchange, string symbol, decimal qty, decimal buyPrice, decimal sellPrice)
    {
        try
        {
            if (!_useVirtualBalances) return;

            // Атомарная операция: все изменения применяются вместе
            var operations = new Dictionary<string, Dictionary<string, decimal>>
            {
                [buyExchange] = new Dictionary<string, decimal>
                {
                    ["USDT"] = -qty * buyPrice,
                    [symbol] = qty
                },
                [sellExchange] = new Dictionary<string, decimal>
                {
                    [symbol] = -qty,
                    ["USDT"] = qty * sellPrice
                }
            };

            bool success = _virtualBalanceManager.TryExecuteBatch(operations);

            if (!success)
            {
                ConsoleLogger.Error($"[VirtualBalance] КРИТИЧЕСКАЯ ОШИБКА: не удалось атомарно обновить балансы для сделки {symbol}: {buyExchange} -> {sellExchange}. Балансы НЕ изменены.");
                return;
            }

            ConsoleLogger.Info($"[VirtualBalance] Атомарно обновлены балансы после сделки {symbol}: {buyExchange} -> {sellExchange}");
            await TakeSnapshotAsync("TRADE");

            if (_rebalanceConfig.EnablePendingRebalance)
            {
                await ScheduleRebalanceAsync(buyExchange, sellExchange, symbol, qty, buyPrice, sellPrice);
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[BalanceManager] Ошибка в UpdateBalancesAfterTrade: {ex.Message}");
        }
    }

    /// <summary>
    /// Планирует отложенную балансировку после сделки.
    /// Создаёт два отложенных ордера:
    /// 1. На бирже покупки: продать монету, когда цена вырастет до buyPrice + fees + profit
    /// 2. На бирже продажи: купить монету, когда цена упадёт до sellPrice - fees - profit
    /// </summary>
    public async Task ScheduleRebalanceAsync(string buyExchange, string sellExchange, string symbol, decimal qty, decimal buyPrice, decimal sellPrice)
    {
        if (!_rebalanceConfig.Enabled) return;

        // Используем РЕАЛЬНЫЕ maker-комиссии из конфига (лимитные ордера)
        decimal feePctBuy = _config.GetFeePct(buyExchange, isMaker: true);
        decimal feePctSell = _config.GetFeePct(sellExchange, isMaker: true);
        decimal totalFeePct = feePctBuy + feePctSell;
        decimal minProfitPct = _rebalanceConfig.MinProfitForRebalancePct / 100m;

        // На бирже покупки: продаём монету, когда цена вырастет
        decimal targetSellPrice = buyPrice * (1 + totalFeePct + minProfitPct);

        // На бирже продажи: покупаем монету, когда цена упадёт
        decimal targetBuyPrice = sellPrice * (1 - totalFeePct - minProfitPct);

        // Создаём отложенные ордера
        var sellOrder = new PendingRebalanceOrder
        {
            Exchange = buyExchange,
            Symbol = symbol,
            Side = OrderSide.Sell,
            TargetPrice = targetSellPrice,
            Qty = qty,
            OriginalPrice = buyPrice,
            CreatedAt = DateTime.UtcNow,
            TimeoutMinutes = _rebalanceConfig.PendingOrderTimeoutMinutes
        };

        var buyOrder = new PendingRebalanceOrder
        {
            Exchange = sellExchange,
            Symbol = symbol,
            Side = OrderSide.Buy,
            TargetPrice = targetBuyPrice,
            Qty = qty,
            OriginalPrice = sellPrice,
            CreatedAt = DateTime.UtcNow,
            TimeoutMinutes = _rebalanceConfig.PendingOrderTimeoutMinutes
        };

        lock (_pendingOrdersLock)
        {
            _pendingOrders.Add(sellOrder);
            _pendingOrders.Add(buyOrder);
        }

        ConsoleLogger.Info($"[PendingRebalance] Созданы отложенные ордера для {symbol}:");
        ConsoleLogger.Info($"  {buyExchange}: SELL {qty:F6} {symbol} @ {targetSellPrice:F6} (исходная: {buyPrice:F6}, fees: {totalFeePct * 100:F3}%)");
        ConsoleLogger.Info($"  {sellExchange}: BUY {qty:F6} {symbol} @ {targetBuyPrice:F6} (исходная: {sellPrice:F6}, fees: {totalFeePct * 100:F3}%)");
    }

    /// <summary>
    /// Проверяет отложенные ордера и исполняет их, если цена достигла целевого уровня.
    /// </summary>
    private async Task CheckPendingOrdersAsync()
    {
        List<PendingRebalanceOrder> ordersToExecute;
        List<PendingRebalanceOrder> ordersToCancel;

        lock (_pendingOrdersLock)
        {
            ordersToExecute = new List<PendingRebalanceOrder>();
            ordersToCancel = new List<PendingRebalanceOrder>();

            foreach (var order in _pendingOrders)
            {
                // Проверяем таймаут
                if ((DateTime.UtcNow - order.CreatedAt).TotalMinutes > order.TimeoutMinutes)
                {
                    ordersToCancel.Add(order);
                    continue;
                }

                // Получаем текущую цену
                var currentPrice = GetCoinPrice(order.Symbol);
                if (currentPrice <= 0) continue;

                // Проверяем, достигла ли цена целевого уровня
                if (order.Side == OrderSide.Sell && currentPrice >= order.TargetPrice)
                {
                    ordersToExecute.Add(order);
                }
                else if (order.Side == OrderSide.Buy && currentPrice <= order.TargetPrice)
                {
                    ordersToExecute.Add(order);
                }
            }
        }

        // Исполняем ордера
        foreach (var order in ordersToExecute)
        {
            await ExecutePendingOrderAsync(order);
            lock (_pendingOrdersLock)
            {
                _pendingOrders.Remove(order);
            }
        }

        // Отменяем просроченные ордера
        foreach (var order in ordersToCancel)
        {
            ConsoleLogger.Warning($"[PendingRebalance] Таймаут: отменён ордер {order.Side} {order.Qty:F6} {order.Symbol} на {order.Exchange} (ждём {(DateTime.UtcNow - order.CreatedAt).TotalMinutes:F0} мин)");
            lock (_pendingOrdersLock)
            {
                _pendingOrders.Remove(order);
            }
        }
    }

    /// <summary>
    /// Исполняет отложенный ордер.
    /// </summary>
    private async Task ExecutePendingOrderAsync(PendingRebalanceOrder order)
    {
        var currentPrice = GetCoinPrice(order.Symbol);
        if (currentPrice <= 0)
        {
            ConsoleLogger.Warning($"[PendingRebalance] Не удалось получить цену {order.Symbol}, ордер отменён");
            return;
        }

        ConsoleLogger.Info($"[PendingRebalance] Исполнение ордера: {order.Side} {order.Qty:F6} {order.Symbol} на {order.Exchange}");
        ConsoleLogger.Info($"  Целевая цена: {order.TargetPrice:F6}, текущая цена: {currentPrice:F6}");

        if (_useVirtualBalances)
        {
            // Используем РЕАЛЬНЫЕ maker-комиссии (лимитные ордера)
            decimal feePct = _config.GetFeePct(order.Exchange, isMaker: true);

            if (order.Side == OrderSide.Sell)
            {
                // Продаём монету за USDT
                var usdtReceived = order.Qty * currentPrice * (1 - feePct);
                _virtualBalanceManager.UpdateBalance(order.Exchange, order.Symbol, -order.Qty);
                _virtualBalanceManager.UpdateBalance(order.Exchange, "USDT", usdtReceived);
                ConsoleLogger.Success($"[PendingRebalance] ВИРТУАЛЬНАЯ продажа {order.Qty:F6} {order.Symbol} на {order.Exchange} по цене {currentPrice:F6} → получено {usdtReceived:F2} USDT (fee={feePct * 100:F3}%)");
            }
            else if (order.Side == OrderSide.Buy)
            {
                // Покупаем монету за USDT
                var usdtSpent = order.Qty * currentPrice * (1 + feePct);
                _virtualBalanceManager.UpdateBalance(order.Exchange, "USDT", -usdtSpent);
                _virtualBalanceManager.UpdateBalance(order.Exchange, order.Symbol, order.Qty);
                ConsoleLogger.Success($"[PendingRebalance] ВИРТУАЛЬНАЯ покупка {order.Qty:F6} {order.Symbol} на {order.Exchange} по цене {currentPrice:F6} за {usdtSpent:F2} USDT (fee={feePct * 100:F3}%)");
            }

            await TakeSnapshotAsync("PENDING_REBALANCE");
        }
        else
        {
            ConsoleLogger.Warning($"[PendingRebalance] РЕАЛЬНОЕ исполнение НЕ РЕАЛИЗОВАНО");
        }
    }

    public void RequestRebalance(string exchange)
    {
        ConsoleLogger.Warning($"[BalanceManager] Получен запрос на ребалансировку биржи {exchange}");
        _ = Task.Run(async () =>
        {
            try
            {
                await CheckAndRebalanceAsync();
            }
            catch (Exception ex)
            {
                ConsoleLogger.Error($"[BalanceManager] Ошибка в RequestRebalance: {ex.Message}");
            }
        });
    }

    public async Task<bool> IsExchangeLowOnUsdtAsync(string exchange)
    {
        if (!_rebalanceConfig.Enabled) return false;

        var balances = await GetBalancesAsync(exchange);
        if (balances == null || balances.Count == 0) return false;

        return balances.TryGetValue("USDT", out var usdt) && usdt < _rebalanceConfig.MinUsdtBalance;
    }

    public async Task<bool> IsExchangeLowOnCoinAsync(string exchange, string symbol)
    {
        if (!_rebalanceConfig.Enabled) return false;

        var balances = await GetBalancesAsync(exchange);
        if (balances == null || balances.Count == 0) return false;

        if (!balances.TryGetValue(symbol, out var amount)) return true;

        var price = GetCoinPrice(symbol);
        if (price <= 0) return false;

        var valueUsd = amount * price;
        return valueUsd < _rebalanceConfig.MinBalancePerCoinUsd;
    }

    public async Task<Dictionary<string, decimal>> GetBalancesAsync(string exchange)
    {
        if (_useVirtualBalances)
        {
            return _virtualBalanceManager.GetBalances(exchange);
        }
        else
        {
            ConsoleLogger.Debug($"[BalanceManager] Запрос балансов для {exchange} (API биржи пока не реализовано)");
            return null;
        }
    }

    public BalanceSessionStatistics GetSessionStatistics() => _sessionStats;
    public BalanceSnapshot GetCurrentSnapshot() => _sessionStats.CurrentSnapshot;
    public List<BalanceSnapshot> GetSnapshotHistory() => _sessionStats.History;
    public int GetPendingOrdersCount() => _pendingOrders.Count;

    // =====================================================================
    // ВНУТРЕННИЕ МЕТОДЫ
    // =====================================================================

    private async Task CheckAndRebalanceAsync()
    {
        lock (_rebalanceLock)
        {
            if (_isRebalancing) return;
            _isRebalancing = true;
        }

        try
        {
            ConsoleLogger.Info("[BalanceManager] Начало проверки балансов...");

            var exchangeBalances = new Dictionary<string, Dictionary<string, decimal>>();

            foreach (var exchange in _config.Exchanges.Keys)
            {
                var balances = await GetBalancesAsync(exchange);
                if (balances != null && balances.Count > 0)
                {
                    exchangeBalances[exchange] = balances;
                }
            }

            if (exchangeBalances.Count == 0)
            {
                ConsoleLogger.Warning("[BalanceManager] Не удалось получить балансы ни с одной биржи.");
                return;
            }

            foreach (var kvp in exchangeBalances)
            {
                var usdt = kvp.Value.TryGetValue("USDT", out var u) ? u : 0;
                ConsoleLogger.Info($"[BalanceManager] {kvp.Key}: USDT={usdt:F2}");
            }

            var needsRebalance = AnalyzeDisbalance(exchangeBalances);

            if (needsRebalance.Count > 0)
            {
                ConsoleLogger.Warning($"[BalanceManager] Обнаружен дисбаланс на биржах: {string.Join(", ", needsRebalance.Keys)}");
                await RebalanceAsync(needsRebalance);
            }
            else
            {
                ConsoleLogger.Info("[BalanceManager] Балансы в норме, ребалансировка не требуется.");
            }

            _lastRebalanceTime = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[BalanceManager] Ошибка в CheckAndRebalanceAsync: {ex.Message}");
        }
        finally
        {
            lock (_rebalanceLock)
            {
                _isRebalancing = false;
            }
        }
    }

    private Dictionary<string, string> AnalyzeDisbalance(Dictionary<string, Dictionary<string, decimal>> exchangeBalances)
    {
        var needsRebalance = new Dictionary<string, string>();

        foreach (var kvp in exchangeBalances)
        {
            var exchange = kvp.Key;
            var balances = kvp.Value;
            var issues = new List<string>();

            if (balances.TryGetValue("USDT", out var usdt))
            {
                if (usdt < _rebalanceConfig.MinUsdtBalance)
                    issues.Add($"USDT слишком мало ({usdt:F2} < {_rebalanceConfig.MinUsdtBalance})");
                else if (usdt > _rebalanceConfig.MaxUsdtBalance)
                    issues.Add($"USDT слишком много ({usdt:F2} > {_rebalanceConfig.MaxUsdtBalance})");
            }
            else
            {
                issues.Add("USDT отсутствует");
            }

            foreach (var coin in _rebalanceConfig.CoinsToHold)
            {
                if (balances.TryGetValue(coin, out var amount))
                {
                    var price = GetCoinPrice(coin);
                    if (price > 0)
                    {
                        var valueUsd = amount * price;
                        if (valueUsd < _rebalanceConfig.MinBalancePerCoinUsd)
                            issues.Add($"{coin} слишком мало (${valueUsd:F2} < ${_rebalanceConfig.MinBalancePerCoinUsd})");
                    }
                }
                else
                {
                    if (_config.GetAllSymbols().Contains(coin, StringComparer.OrdinalIgnoreCase))
                    {
                        issues.Add($"{coin} отсутствует");
                    }
                }
            }

            if (issues.Count > 0)
                needsRebalance[exchange] = string.Join("; ", issues);
        }

        return needsRebalance;
    }

    private async Task RebalanceAsync(Dictionary<string, string> needsRebalance)
    {
        ConsoleLogger.Info("[BalanceManager] Начало ребалансировки...");

        if (_rebalanceConfig.PauseTradingDuringRebalance)
        {
            await _executionBot.PauseTradingAsync();
            ConsoleLogger.Warning("[BalanceManager] Торговля поставлена на паузу для балансировки");
        }

        try
        {
            int actionsExecuted = 0;

            foreach (var kvp in needsRebalance)
            {
                if (actionsExecuted >= _rebalanceConfig.MaxRebalanceTradesPerCycle)
                {
                    ConsoleLogger.Warning($"[BalanceManager] Достигнут лимит действий за цикл ({_rebalanceConfig.MaxRebalanceTradesPerCycle})");
                    break;
                }

                var exchange = kvp.Key;
                ConsoleLogger.Info($"[BalanceManager] Ребалансировка {exchange}: {kvp.Value}");

                var balances = await GetBalancesAsync(exchange);
                if (balances == null) continue;

                if (balances.TryGetValue("USDT", out var usdt) && usdt < _rebalanceConfig.MinUsdtBalance)
                {
                    await SellCoinsToUsdtAsync(exchange, balances);
                    actionsExecuted++;
                }
                else if (balances.TryGetValue("USDT", out var usdt2) && usdt2 > _rebalanceConfig.MaxUsdtBalance)
                {
                    await BuyCoinsWithUsdtAsync(exchange, usdt2);
                    actionsExecuted++;
                }
                else
                {
                    if (balances.TryGetValue("USDT", out var usdt3) && usdt3 > _rebalanceConfig.MinUsdtBalance)
                    {
                        await RebalanceMissingCoinsAsync(exchange, balances);
                        actionsExecuted++;
                    }
                }
            }

            ConsoleLogger.Info($"[BalanceManager] Ребалансировка завершена. Выполнено действий: {actionsExecuted}");
            await TakeSnapshotAsync("REBALANCE");
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[BalanceManager] Ошибка в RebalanceAsync: {ex.Message}");
        }
        finally
        {
            if (_rebalanceConfig.PauseTradingDuringRebalance)
            {
                await _executionBot.ResumeTradingAsync();
                ConsoleLogger.Success("[BalanceManager] Торговля возобновлена после балансировки");
            }
        }
    }

    private async Task SellCoinsToUsdtAsync(string exchange, Dictionary<string, decimal> balances)
    {
        ConsoleLogger.Info($"[BalanceManager] {exchange}: продажа монет для пополнения USDT");

        // Используем РЕАЛЬНУЮ taker-комиссию из конфига (рыночные ордера)
        decimal feePct = _config.GetFeePct(exchange, isMaker: false);

        foreach (var coin in _rebalanceConfig.CoinsToHold)
        {
            if (!balances.TryGetValue(coin, out var amount) || amount <= 0) continue;

            var price = GetCoinPrice(coin);
            if (price <= 0) continue;

            var valueUsd = amount * price;

            if (valueUsd > _rebalanceConfig.MinBalancePerCoinUsd * 1.5m)
            {
                var sellAmount = amount * 0.5m;
                var usdtReceived = sellAmount * price * (1 - feePct);

                ConsoleLogger.Info($"[BalanceManager] {exchange}: продажа {sellAmount:F6} {coin} по цене {price:F4} → получим {usdtReceived:F2} USDT (fee={feePct * 100:F3}%)");

                if (_useVirtualBalances)
                {
                    _virtualBalanceManager.UpdateBalance(exchange, coin, -sellAmount);
                    _virtualBalanceManager.UpdateBalance(exchange, "USDT", usdtReceived);
                    ConsoleLogger.Success($"[BalanceManager] {exchange}: ВИРТУАЛЬНАЯ продажа {sellAmount:F6} {coin} выполнена, получено {usdtReceived:F2} USDT");
                }
                else
                {
                    ConsoleLogger.Warning($"[BalanceManager] {exchange}: РЕАЛЬНАЯ продажа НЕ РЕАЛИЗОВАНА");
                }

                var newBalances = await GetBalancesAsync(exchange);
                if (newBalances != null && newBalances.TryGetValue("USDT", out var newUsdt) && newUsdt >= _rebalanceConfig.MinUsdtBalance)
                {
                    ConsoleLogger.Info($"[BalanceManager] {exchange}: USDT достиг целевого уровня ({newUsdt:F2}), прекращаем продажу");
                    return;
                }
            }
        }
    }

    private async Task BuyCoinsWithUsdtAsync(string exchange, decimal usdtBalance)
    {
        ConsoleLogger.Info($"[BalanceManager] {exchange}: покупка монет на излишек USDT");

        // Используем РЕАЛЬНУЮ taker-комиссию из конфига (рыночные ордера)
        decimal feePct = _config.GetFeePct(exchange, isMaker: false);

        var excessUsdt = usdtBalance - _rebalanceConfig.MaxUsdtBalance;
        if (excessUsdt <= 0) return;

        var usdtPerCoin = excessUsdt / _rebalanceConfig.CoinsToHold.Count;

        foreach (var coin in _rebalanceConfig.CoinsToHold)
        {
            var price = GetCoinPrice(coin);
            if (price <= 0) continue;

            var buyAmount = usdtPerCoin / price;
            var usdtSpent = buyAmount * price * (1 + feePct);

            if (usdtSpent > usdtBalance) continue;

            ConsoleLogger.Info($"[BalanceManager] {exchange}: покупка {buyAmount:F6} {coin} по цене {price:F4} за {usdtSpent:F2} USDT (fee={feePct * 100:F3}%)");

            if (_useVirtualBalances)
            {
                _virtualBalanceManager.UpdateBalance(exchange, "USDT", -usdtSpent);
                _virtualBalanceManager.UpdateBalance(exchange, coin, buyAmount);
                ConsoleLogger.Success($"[BalanceManager] {exchange}: ВИРТУАЛЬНАЯ покупка {buyAmount:F6} {coin} выполнена за {usdtSpent:F2} USDT");
            }
            else
            {
                ConsoleLogger.Warning($"[BalanceManager] {exchange}: РЕАЛЬНАЯ покупка НЕ РЕАЛИЗОВАНА");
            }
        }
    }

    private async Task RebalanceMissingCoinsAsync(string exchange, Dictionary<string, decimal> balances)
    {
        if (!balances.TryGetValue("USDT", out var usdt)) return;

        // Используем РЕАЛЬНУЮ taker-комиссию из конфига (рыночные ордера)
        decimal feePct = _config.GetFeePct(exchange, isMaker: false);

        var availableUsdt = (usdt - _rebalanceConfig.MinUsdtBalance) * 0.5m;
        if (availableUsdt <= 0) return;

        var missingCoins = new List<string>();
        foreach (var coin in _rebalanceConfig.CoinsToHold)
        {
            var price = GetCoinPrice(coin);
            if (price <= 0) continue;

            if (!balances.TryGetValue(coin, out var amount))
            {
                missingCoins.Add(coin);
                continue;
            }

            var valueUsd = amount * price;
            if (valueUsd < _rebalanceConfig.MinBalancePerCoinUsd)
            {
                missingCoins.Add(coin);
            }
        }

        if (missingCoins.Count == 0) return;

        ConsoleLogger.Info($"[BalanceManager] {exchange}: докупка недостающих монет: {string.Join(", ", missingCoins)}");

        var usdtPerCoin = availableUsdt / missingCoins.Count;

        foreach (var coin in missingCoins)
        {
            var price = GetCoinPrice(coin);
            if (price <= 0) continue;

            var buyAmount = usdtPerCoin / price;
            var usdtSpent = buyAmount * price * (1 + feePct);

            if (usdtSpent > availableUsdt) continue;

            ConsoleLogger.Info($"[BalanceManager] {exchange}: покупка {buyAmount:F6} {coin} по цене {price:F4} за {usdtSpent:F2} USDT (fee={feePct * 100:F3}%)");

            if (_useVirtualBalances)
            {
                _virtualBalanceManager.UpdateBalance(exchange, "USDT", -usdtSpent);
                _virtualBalanceManager.UpdateBalance(exchange, coin, buyAmount);
                ConsoleLogger.Success($"[BalanceManager] {exchange}: ВИРТУАЛЬНАЯ покупка {buyAmount:F6} {coin} выполнена за {usdtSpent:F2} USDT");
            }
            else
            {
                ConsoleLogger.Warning($"[BalanceManager] {exchange}: РЕАЛЬНАЯ покупка НЕ РЕАЛИЗОВАНА");
            }
        }
    }

    private decimal GetCoinPrice(string coin)
    {
        try
        {
            var snapshot = _engine.GetMarketSnapshot(coin);
            if (snapshot == null || snapshot.Count == 0) return 0;

            var validPrices = snapshot.Where(s => s.Price > 0).ToList();
            if (validPrices.Count == 0) return 0;

            return validPrices.Average(s => s.Price);
        }
        catch (Exception ex)
        {
            ConsoleLogger.Debug($"[BalanceManager] Ошибка получения цены {coin}: {ex.Message}");
            return 0;
        }
    }

    // =====================================================================
    // ЛОГИРОВАНИЕ СТАТИСТИКИ БАЛАНСОВ
    // =====================================================================

    private async Task TakeSnapshotAsync(string eventType)
    {
        var snapshot = new BalanceSnapshot
        {
            Timestamp = DateTime.UtcNow,
            EventType = eventType
        };

        foreach (var exchange in _config.Exchanges.Keys)
        {
            var balances = await GetBalancesAsync(exchange);
            if (balances != null && balances.Count > 0)
            {
                snapshot.Balances[exchange] = new Dictionary<string, decimal>(balances);
            }
        }

        if (_sessionStats.CurrentSnapshot != null)
        {
            foreach (var exchange in snapshot.Balances.Keys)
            {
                snapshot.Changes[exchange] = new Dictionary<string, decimal>();
                foreach (var currency in snapshot.Balances[exchange].Keys)
                {
                    var previous = _sessionStats.CurrentSnapshot.Balances
                        .TryGetValue(exchange, out var prevBalances) && prevBalances.TryGetValue(currency, out var prev) ? prev : 0;
                    var current = snapshot.Balances[exchange][currency];
                    snapshot.Changes[exchange][currency] = current - previous;
                }
            }
        }

        if (_sessionStats.InitialSnapshot == null)
        {
            _sessionStats.InitialSnapshot = snapshot;
            _sessionStats.SessionStart = snapshot.Timestamp;
            ConsoleLogger.Info($"[BalanceManager] Начальный снимок балансов сделан. Бирж: {snapshot.Balances.Count}");
        }

        _sessionStats.CurrentSnapshot = snapshot;
        _sessionStats.LastUpdate = snapshot.Timestamp;
        _sessionStats.History.Add(snapshot);

        if (eventType == "REBALANCE")
            _sessionStats.RebalanceCount++;
        else if (eventType == "TRADE")
            _sessionStats.TradeCount++;

        LogSnapshotToConsole(snapshot);

        if (_logBalancesToFile)
        {
            await SaveSnapshotToFileAsync();
        }
    }

    private void LogSnapshotToConsole(BalanceSnapshot snapshot)
    {
        ConsoleLogger.Info($"[BalanceStats] {snapshot.EventType} @ {snapshot.Timestamp:HH:mm:ss}");
        foreach (var exchange in snapshot.Balances.Keys.OrderBy(e => e))
        {
            var usdt = snapshot.Balances[exchange].TryGetValue("USDT", out var u) ? u : 0;
            var change = snapshot.Changes.TryGetValue(exchange, out var ch) && ch.TryGetValue("USDT", out var c) ? c : 0;
            var changeStr = change != 0 ? $" ({(change > 0 ? "+" : "")}{change:F2})" : "";
            ConsoleLogger.Info($"  {exchange}: USDT={usdt:F2}{changeStr}");
        }
    }

    private async Task SaveSnapshotToFileAsync()
    {
        try
        {
            var data = new
            {
                SessionStart = _sessionStats.SessionStart,
                LastUpdate = _sessionStats.LastUpdate,
                RebalanceCount = _sessionStats.RebalanceCount,
                TradeCount = _sessionStats.TradeCount,
                PendingOrdersCount = _pendingOrders.Count,
                InitialSnapshot = _sessionStats.InitialSnapshot,
                CurrentSnapshot = _sessionStats.CurrentSnapshot,
                TotalChanges = _sessionStats.GetTotalChanges(),
                History = _sessionStats.History
            };

            var json = JsonSerializer.Serialize(data, new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            });

            await File.WriteAllTextAsync(_balanceLogPath, json);
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[BalanceStats] Ошибка сохранения в файл: {ex.Message}");
        }
    }
}

/// <summary>
/// Отложенный ордер на балансировку.
/// </summary>
public class PendingRebalanceOrder
{
    public string Exchange { get; set; } = "";
    public string Symbol { get; set; } = "";
    public OrderSide Side { get; set; }
    public decimal TargetPrice { get; set; }
    public decimal Qty { get; set; }
    public decimal OriginalPrice { get; set; }
    public DateTime CreatedAt { get; set; }
    public int TimeoutMinutes { get; set; }
}

public class BalanceSnapshot
{
    public DateTime Timestamp { get; set; }
    public string EventType { get; set; } = "";
    public Dictionary<string, Dictionary<string, decimal>> Balances { get; set; } = new();
    public Dictionary<string, Dictionary<string, decimal>> Changes { get; set; } = new();

    public decimal GetTotalUsdValue(Dictionary<string, decimal> prices)
    {
        decimal total = 0;
        foreach (var exchangeBalances in Balances.Values)
        {
            foreach (var kvp in exchangeBalances)
            {
                if (kvp.Key == "USDT")
                    total += kvp.Value;
                else if (prices.TryGetValue(kvp.Key, out var price))
                    total += kvp.Value * price;
            }
        }
        return total;
    }
}

public class BalanceSessionStatistics
{
    public DateTime SessionStart { get; set; }
    public DateTime LastUpdate { get; set; }
    public BalanceSnapshot InitialSnapshot { get; set; }
    public BalanceSnapshot CurrentSnapshot { get; set; }
    public List<BalanceSnapshot> History { get; set; } = new();
    public int RebalanceCount { get; set; }
    public int TradeCount { get; set; }

    public Dictionary<string, Dictionary<string, decimal>> GetTotalChanges()
    {
        var changes = new Dictionary<string, Dictionary<string, decimal>>();
        if (InitialSnapshot == null || CurrentSnapshot == null) return changes;

        var allExchanges = InitialSnapshot.Balances.Keys.Union(CurrentSnapshot.Balances.Keys);
        foreach (var exchange in allExchanges)
        {
            changes[exchange] = new Dictionary<string, decimal>();
            var initialBalances = InitialSnapshot.Balances.TryGetValue(exchange, out var ib) ? ib : new Dictionary<string, decimal>();
            var currentBalances = CurrentSnapshot.Balances.TryGetValue(exchange, out var cb) ? cb : new Dictionary<string, decimal>();
            var allCurrencies = initialBalances.Keys.Union(currentBalances.Keys);

            foreach (var currency in allCurrencies)
            {
                var initial = initialBalances.TryGetValue(currency, out var i) ? i : 0;
                var current = currentBalances.TryGetValue(currency, out var c) ? c : 0;
                changes[exchange][currency] = current - initial;
            }
        }
        return changes;
    }
}