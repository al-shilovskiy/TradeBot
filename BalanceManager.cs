// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: BalanceManager.cs
// Version: 1.2.4
// Description: Модуль балансировки портфеля. Поддержка двух режимов:
//              "реальный" (через API биржи) и "виртуальный" (через VirtualBalanceManager).
//              Ребалансировка выполняется ВНУТРИ каждой биржи (продажа/покупка монет),
//              без межбиржевых переводов.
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

        await TakeSnapshotAsync("START");

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_rebalanceConfig.CheckIntervalMinutes * 60 * 1000, ct);
                await CheckAndRebalanceAsync();
            }
        }
        catch (OperationCanceledException)
        {
            ConsoleLogger.Info("[BalanceManager] Остановлен.");
        }
    }

    /// <summary>
    /// Проверка USDT на бирже покупки (вызывается из ExecutionBot.OnTradeSignal).
    /// </summary>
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

    /// <summary>
    /// Проверка наличия монеты на бирже продажи (вызывается из ExecutionBot.OnTradeSignal).
    /// </summary>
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
    /// С защитой от отрицательных балансов.
    /// </summary>
    public async void UpdateBalancesAfterTrade(string buyExchange, string sellExchange, string symbol, decimal qty, decimal buyPrice, decimal sellPrice)
    {
        try
        {
            if (!_useVirtualBalances) return;

            // ПРОВЕРКА: достаточно ли монеты на бирже продажи?
            var sellBalances = _virtualBalanceManager.GetBalances(sellExchange);
            if (sellBalances.TryGetValue(symbol, out var currentQty) && currentQty < qty)
            {
                ConsoleLogger.Error($"[VirtualBalance] КРИТИЧЕСКАЯ ОШИБКА: попытка продать {qty:F6} {symbol} на {sellExchange}, но баланс только {currentQty:F6}. Сделка отменена.");
                // Откатываем покупку на buyExchange
                _virtualBalanceManager.UpdateBalance(buyExchange, "USDT", qty * buyPrice);
                _virtualBalanceManager.UpdateBalance(buyExchange, symbol, -qty);
                return;
            }

            // Покупка на buyExchange: уменьшаем USDT, увеличиваем symbol
            _virtualBalanceManager.UpdateBalance(buyExchange, "USDT", -qty * buyPrice);
            _virtualBalanceManager.UpdateBalance(buyExchange, symbol, qty);

            // Продажа на sellExchange: уменьшаем symbol, увеличиваем USDT
            _virtualBalanceManager.UpdateBalance(sellExchange, symbol, -qty);
            _virtualBalanceManager.UpdateBalance(sellExchange, "USDT", qty * sellPrice);

            ConsoleLogger.Info($"[VirtualBalance] Обновлены балансы после сделки {symbol}: {buyExchange} -> {sellExchange}");
            await TakeSnapshotAsync("TRADE");
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[BalanceManager] Ошибка в UpdateBalancesAfterTrade: {ex.Message}");
        }
    }

    /// <summary>
    /// Запрос на внеплановую ребалансировку.
    /// </summary>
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

    /// <summary>
    /// Проверка: мало ли USDT на бирже.
    /// </summary>
    public async Task<bool> IsExchangeLowOnUsdtAsync(string exchange)
    {
        if (!_rebalanceConfig.Enabled) return false;

        var balances = await GetBalancesAsync(exchange);
        if (balances == null || balances.Count == 0) return false;

        return balances.TryGetValue("USDT", out var usdt) && usdt < _rebalanceConfig.MinUsdtBalance;
    }

    /// <summary>
    /// Проверка: мало ли монеты на бирже.
    /// </summary>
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

    /// <summary>
    /// Публичный метод получения балансов биржи (используется ExecutionBot).
    /// </summary>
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

    // =====================================================================
    // ВНУТРЕННИЕ МЕТОДЫ
    // =====================================================================

    private async Task CheckAndRebalanceAsync()
    {
        lock (_rebalanceLock)
        {
            if (_isRebalancing) return;
            if ((DateTime.UtcNow - _lastRebalanceTime).TotalMinutes < _rebalanceConfig.CooldownAfterRebalanceMinutes) return;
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

            // Логируем текущие балансы для отладки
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

    /// <summary>
    /// Выполняет ВНУТРИБИРЖЕВУЮ ребалансировку.
    /// На биржах с избытком USDT — покупает монеты.
    /// На биржах с недостатком USDT — продаёт монеты.
    /// НИКАКИХ межбиржевых переводов!
    /// </summary>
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
                else if (balances.TryGetValue("USDT", out var usdt2) && usdt2 > _rebalanceConfig.MinUsdtBalance)
                {
                    // Всегда докупать недостающие монеты, если USDT > минимума
                    await RebalanceMissingCoinsAsync(exchange, balances);
                    actionsExecuted++;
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

    /// <summary>
    /// Продаёт монеты на бирже для пополнения USDT (внутрибиржевая операция).
    /// </summary>
    private async Task SellCoinsToUsdtAsync(string exchange, Dictionary<string, decimal> balances)
    {
        ConsoleLogger.Info($"[BalanceManager] {exchange}: продажа монет для пополнения USDT");

        foreach (var coin in _rebalanceConfig.CoinsToHold)
        {
            if (!balances.TryGetValue(coin, out var amount) || amount <= 0) continue;

            var price = GetCoinPrice(coin);
            if (price <= 0)
            {
                ConsoleLogger.Debug($"[BalanceManager] {exchange}: цена {coin} = 0, пропускаем");
                continue;
            }

            var valueUsd = amount * price;

            // Продаём только если монета значительно выше минимума (оставляем запас)
            if (valueUsd > _rebalanceConfig.MinBalancePerCoinUsd * 1.5m)
            {
                var sellAmount = amount * 0.5m;
                var usdtReceived = sellAmount * price * 0.998m; // за вычетом комиссии 0.2%

                ConsoleLogger.Info($"[BalanceManager] {exchange}: продажа {sellAmount:F6} {coin} по цене {price:F4} → получим {usdtReceived:F2} USDT");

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

                // Проверяем, достигли ли мы целевого баланса USDT
                var newBalances = await GetBalancesAsync(exchange);
                if (newBalances != null && newBalances.TryGetValue("USDT", out var newUsdt) && newUsdt >= _rebalanceConfig.MinUsdtBalance)
                {
                    ConsoleLogger.Info($"[BalanceManager] {exchange}: USDT достиг целевого уровня ({newUsdt:F2}), прекращаем продажу");
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Покупает монеты на бирже на излишек USDT (внутрибиржевая операция).
    /// </summary>
    private async Task BuyCoinsWithUsdtAsync(string exchange, decimal usdtBalance)
    {
        ConsoleLogger.Info($"[BalanceManager] {exchange}: покупка монет на излишек USDT");

        var excessUsdt = usdtBalance - _rebalanceConfig.MaxUsdtBalance;
        if (excessUsdt <= 0) return;

        // Распределяем излишек равномерно между всеми монетами из списка
        var usdtPerCoin = excessUsdt / _rebalanceConfig.CoinsToHold.Count;

        foreach (var coin in _rebalanceConfig.CoinsToHold)
        {
            var price = GetCoinPrice(coin);
            if (price <= 0)
            {
                ConsoleLogger.Debug($"[BalanceManager] {exchange}: цена {coin} = 0, пропускаем");
                continue;
            }

            var buyAmount = usdtPerCoin / price;
            var usdtSpent = buyAmount * price * 1.002m; // с учётом комиссии 0.2%

            // Защита от слишком больших покупок
            if (usdtSpent > usdtBalance)
            {
                ConsoleLogger.Warning($"[BalanceManager] {exchange}: попытка потратить {usdtSpent:F2} USDT, но доступно только {usdtBalance:F2}. Пропускаем.");
                continue;
            }

            ConsoleLogger.Info($"[BalanceManager] {exchange}: покупка {buyAmount:F6} {coin} по цене {price:F4} за {usdtSpent:F2} USDT");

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

    /// <summary>
    /// Докупает конкретные недостающие монеты (когда USDT в норме, но монет мало).
    /// </summary>
    private async Task RebalanceMissingCoinsAsync(string exchange, Dictionary<string, decimal> balances)
    {
        if (!balances.TryGetValue("USDT", out var usdt)) return;

        // Используем только 50% от доступного USDT сверх минимума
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
            var usdtSpent = buyAmount * price * 1.002m;

            if (usdtSpent > availableUsdt) continue;

            ConsoleLogger.Info($"[BalanceManager] {exchange}: покупка {buyAmount:F6} {coin} по цене {price:F4} за {usdtSpent:F2} USDT");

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

    /// <summary>
    /// Получает текущую цену монеты из MarketDataEngine (средняя по всем биржам).
    /// С защитой от деления на ноль и некорректных данных.
    /// </summary>
    private decimal GetCoinPrice(string coin)
    {
        try
        {
            var snapshot = _engine.GetMarketSnapshot(coin);
            if (snapshot == null || snapshot.Count == 0) return 0;

            // Берём только валидные цены (> 0)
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

        // Вычисляем изменения относительно предыдущего снимка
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

        // Обновляем сессионную статистику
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

// =====================================================================
// КЛАССЫ ДЛЯ СТАТИСТИКИ БАЛАНСОВ
// =====================================================================

/// <summary>
/// Снимок балансов всех бирж в конкретный момент времени.
/// </summary>
public class BalanceSnapshot
{
    public DateTime Timestamp { get; set; }
    public string EventType { get; set; } = ""; // START, REBALANCE, TRADE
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

/// <summary>
/// Сводная статистика по балансам за сессию.
/// </summary>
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