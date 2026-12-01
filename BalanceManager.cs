// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: BalanceManager.cs
// Version: 1.2.0
// Description: Модуль балансировки портфеля. Поддержка двух режимов:
//              "реальный" (через API биржи) и "виртуальный" (через VirtualBalanceManager).
// ============================================================
using System;
using System.Collections.Generic;
using System.Linq;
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
    }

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
    /// Проверка баланса перед сделкой (вызывается из ExecutionBot).
    /// </summary>
    public async Task<bool> CheckFundsAsync(string exchange, string symbol, decimal requiredUsd)
    {
        if (!_rebalanceConfig.Enabled) return true;

        Dictionary<string, decimal> balances;

        if (_useVirtualBalances)
        {
            balances = _virtualBalanceManager.GetBalances(exchange);
        }
        else
        {
            balances = await GetBalancesAsync(exchange);
        }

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
    /// Обновление виртуальных балансов после успешной сделки.
    /// </summary>
    public void UpdateBalancesAfterTrade(string buyExchange, string sellExchange, string symbol, decimal qty, decimal buyPrice, decimal sellPrice)
    {
        if (!_useVirtualBalances) return;

        // Покупка на buyExchange: уменьшаем USDT, увеличиваем symbol
        _virtualBalanceManager.UpdateBalance(buyExchange, "USDT", -qty * buyPrice);
        _virtualBalanceManager.UpdateBalance(buyExchange, symbol, qty);

        // Продажа на sellExchange: уменьшаем symbol, увеличиваем USDT
        _virtualBalanceManager.UpdateBalance(sellExchange, symbol, -qty);
        _virtualBalanceManager.UpdateBalance(sellExchange, "USDT", qty * sellPrice);

        ConsoleLogger.Info($"[VirtualBalance] Обновлены балансы после сделки {symbol}: {buyExchange} -> {sellExchange}");
    }

    /// <summary>
    /// Запрос на внеплановую ребалансировку.
    /// </summary>
    public void RequestRebalance(string exchange)
    {
        ConsoleLogger.Warning($"[BalanceManager] Получен запрос на ребалансировку биржи {exchange}");
        _ = Task.Run(async () => await CheckAndRebalanceAsync());
    }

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
                Dictionary<string, decimal> balances;

                if (_useVirtualBalances)
                {
                    balances = _virtualBalanceManager.GetBalances(exchange);
                }
                else
                {
                    balances = await GetBalancesAsync(exchange);
                }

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
                    issues.Add($"{coin} отсутствует");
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
            int tradesExecuted = 0;

            foreach (var kvp in needsRebalance)
            {
                if (tradesExecuted >= _rebalanceConfig.MaxRebalanceTradesPerCycle)
                {
                    ConsoleLogger.Warning($"[BalanceManager] Достигнут лимит сделок за цикл ({_rebalanceConfig.MaxRebalanceTradesPerCycle})");
                    break;
                }

                var exchange = kvp.Key;
                ConsoleLogger.Info($"[BalanceManager] Ребалансировка {exchange}: {kvp.Value}");

                var balances = await GetBalancesAsync(exchange);
                if (balances == null) continue;

                if (balances.TryGetValue("USDT", out var usdt) && usdt < _rebalanceConfig.MinUsdtBalance)
                {
                    await SellCoinsToUsdtAsync(exchange, balances);
                    tradesExecuted++;
                }
                else if (balances.TryGetValue("USDT", out var usdt2) && usdt2 > _rebalanceConfig.MaxUsdtBalance)
                {
                    await BuyCoinsWithUsdtAsync(exchange, usdt2);
                    tradesExecuted++;
                }
            }

            ConsoleLogger.Info($"[BalanceManager] Ребалансировка завершена. Выполнено действий: {tradesExecuted}");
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

        foreach (var coin in _rebalanceConfig.CoinsToHold)
        {
            if (!balances.TryGetValue(coin, out var amount) || amount <= 0) continue;

            var price = GetCoinPrice(coin);
            if (price <= 0) continue;

            var valueUsd = amount * price;

            if (valueUsd > _rebalanceConfig.MinBalancePerCoinUsd * 1.5m)
            {
                var sellAmount = amount * 0.5m;
                ConsoleLogger.Info($"[BalanceManager] {exchange}: продажа {sellAmount:F6} {coin} по цене {price:F4}");

                if (_useVirtualBalances)
                {
                    // Виртуальная продажа: уменьшаем монету, увеличиваем USDT
                    var usdtReceived = sellAmount * price * 0.998m; // за вычетом комиссии
                    _virtualBalanceManager.UpdateBalance(exchange, coin, -sellAmount);
                    _virtualBalanceManager.UpdateBalance(exchange, "USDT", usdtReceived);
                    ConsoleLogger.Success($"[BalanceManager] {exchange}: ВИРТУАЛЬНАЯ продажа {sellAmount:F6} {coin} выполнена, получено {usdtReceived:F2} USDT");
                }
                else
                {
                    ConsoleLogger.Warning($"[BalanceManager] {exchange}: РЕАЛЬНАЯ продажа НЕ РЕАЛИЗОВАНА (требуется доработка IExchangeExecutor)");
                }
            }
        }
    }

    private async Task BuyCoinsWithUsdtAsync(string exchange, decimal usdtBalance)
    {
        ConsoleLogger.Info($"[BalanceManager] {exchange}: покупка монет на излишек USDT");

        var excessUsdt = usdtBalance - _rebalanceConfig.MaxUsdtBalance;
        if (excessUsdt <= 0) return;

        var usdtPerCoin = excessUsdt / _rebalanceConfig.CoinsToHold.Count;

        foreach (var coin in _rebalanceConfig.CoinsToHold)
        {
            var price = GetCoinPrice(coin);
            if (price <= 0) continue;

            var buyAmount = usdtPerCoin / price;

            ConsoleLogger.Info($"[BalanceManager] {exchange}: покупка {buyAmount:F6} {coin} по цене {price:F4}");

            if (_useVirtualBalances)
            {
                // Виртуальная покупка: уменьшаем USDT, увеличиваем монету
                _virtualBalanceManager.UpdateBalance(exchange, "USDT", -usdtPerCoin);
                _virtualBalanceManager.UpdateBalance(exchange, coin, buyAmount);
                ConsoleLogger.Success($"[BalanceManager] {exchange}: ВИРТУАЛЬНАЯ покупка {buyAmount:F6} {coin} выполнена за {usdtPerCoin:F2} USDT");
            }
            else
            {
                ConsoleLogger.Warning($"[BalanceManager] {exchange}: РЕАЛЬНАЯ покупка НЕ РЕАЛИЗОВАНА (требуется доработка IExchangeExecutor)");
            }
        }
    }

    private async Task<Dictionary<string, decimal>> GetBalancesAsync(string exchange)
    {
        // В реальном режиме здесь будет вызов API биржи
        // Пока возвращаем null (не реализовано)
        ConsoleLogger.Debug($"[BalanceManager] Запрос балансов для {exchange} (не реализовано в текущей версии)");
        return null;
    }

    private decimal GetCoinPrice(string coin)
    {
        var snapshot = _engine.GetMarketSnapshot(coin);
        if (snapshot == null || snapshot.Count == 0) return 0;
        return snapshot.Average(s => s.Price);
    }
}