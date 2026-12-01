// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: ExecutionBot.cs
// Version: 1.2.0
// Description: Модуль исполнения сделок. Фильтрация по API-ключам,
//              поддержка виртуальных балансов и балансировщика.
// ============================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TradeBot.Core;

public class ExecutionBot : IBotController
{
    private readonly MarketDataEngine _engine;
    private readonly IExchangeExecutor _executor;
    private readonly INotificationService _notifier;
    private readonly BotConfig _config;
    private readonly string _csvPath;
    private StreamWriter _csvWriter;
    private readonly Dictionary<string, ActiveTrade> _trades = new();
    private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);
    private readonly Dictionary<string, DateTime> _cooldowns = new();
    private const int CooldownMinutes = 1;
    private long _filled, _unwound, _noFill, _stale, _skippedNoKey, _skippedNoFunds;
    private decimal _totalPnl;
    private bool _isTrading = true;
    private bool _isPaused;
    private BalanceManager _balanceManager; // НЕ readonly — устанавливается через SetBalanceManager

    public ExecutionBot(MarketDataEngine engine, IExchangeExecutor executor, INotificationService notifier, BotConfig config, string outputDir, BalanceManager balanceManager = null)
    {
        _engine = engine;
        _executor = executor;
        _notifier = notifier;
        _config = config;
        _balanceManager = balanceManager;
        Directory.CreateDirectory(outputDir);
        _csvPath = Path.Combine(outputDir, $"execution_results_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
        var fs = new FileStream(_csvPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        _csvWriter = new StreamWriter(fs, System.Text.Encoding.UTF8) { AutoFlush = true };

        var tradable = _config.Exchanges.Keys
            .Where(ex => IsTradable(ex))
            .ToList();
        ConsoleLogger.Info($"[ExecutionBot] Торгуемые биржи: {(tradable.Count > 0 ? string.Join(", ", tradable) : "НЕТ — торговля будет пропускаться")}");
    }

    public void SetBalanceManager(BalanceManager balanceManager)
    {
        _balanceManager = balanceManager;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await _csvWriter.WriteLineAsync("Timestamp;Type;Symbol;BuyEx;SellEx;BuyPrice;SellPrice;Qty;EdgePct;FeesPct;NetPnlUsd;NetPnlPct;Status");
        ConsoleLogger.Info($"[ExecutionBot] Режим: {_config.Mode}. Объём ноги=${_config.Settings.TradeAmount}, мин.edge={_config.Settings.MinEdgePct}%, таймаут={_config.Settings.FillTimeoutSeconds}с, макс.позиций={_config.Settings.MaxConcurrentPositions}\n");

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, ct);
                    await CheckActiveTrades();
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    ConsoleLogger.Error($"[ExecutionBot ERROR] Ошибка в цикле проверки: {ex.Message}");
                }
            }
        }
        finally
        {
            try
            {
                await _csvWriter.FlushAsync();
                _csvWriter.Dispose();
            }
            catch { }

            ConsoleLogger.Info($"\n[ExecutionBot] Итог: FILLED={_filled}, UNWOUND={_unwound}, NO_FILL={_noFill}, STALE={_stale}, ПРОПУЩЕНО(НЕТ КЛЮЧЕЙ)={_skippedNoKey}, ПРОПУЩЕНО(НЕТ БАЛАНСА)={_skippedNoFunds}, PnL=${_totalPnl:+0.00;-0.00}");
        }
    }

    public async void OnTradeSignal(TradeSignal sig)
    {
        try
        {
            if (!_isTrading || _isPaused) return;
            if (!_engine.IsReady) return;
            if (sig.Type != "XSPREAD") return;

            var snapshot = _engine.GetMarketSnapshot(sig.Symbol);
            if (snapshot == null || snapshot.Count < _config.Settings.MinExchangesPerSymbol)
            {
                Interlocked.Increment(ref _stale);
                return;
            }

            var tradableBooks = snapshot
                .Where(s => IsTradable(s.Exchange))
                .ToList();

            if (tradableBooks.Count < 2)
            {
                Interlocked.Increment(ref _skippedNoKey);
                ConsoleLogger.Debug($"[ExecBot] Пропуск {sig.Symbol}: найдено {tradableBooks.Count} бирж с ключами (нужно 2+)");
                return;
            }

            // Находим лучшую биржу для покупки и продажи среди торгуемых
            var buyBook = tradableBooks.OrderBy(s => s.Ask).First();
            var sellBook = tradableBooks.OrderByDescending(s => s.Bid).First();

            if (buyBook.Exchange == sellBook.Exchange)
                return;

            decimal liveBuyPrice = buyBook.Ask;
            decimal liveSellPrice = sellBook.Bid;
            decimal liveEdge = (liveSellPrice - liveBuyPrice) / liveBuyPrice * 100m;

            if (liveEdge < _config.Settings.MinEdgePct)
            {
                Interlocked.Increment(ref _stale);
                ConsoleLogger.Debug($"- [{DateTime.UtcNow:HH:mm:ss:fff}] {sig.Symbol} STALE: сигнал edge={sig.EdgePct:F3}% -> edge между торгуемыми ({buyBook.Exchange}->{sellBook.Exchange})={liveEdge:F3}%");
                return;
            }

            // === Проверка достаточности виртуального/реального баланса ===
            if (_balanceManager != null)
            {
                bool hasFunds = await _balanceManager.CheckFundsAsync(buyBook.Exchange, sig.Symbol, _config.Settings.TradeAmount);
                if (!hasFunds)
                {
                    Interlocked.Increment(ref _skippedNoFunds);
                    ConsoleLogger.Debug($"[ExecBot] Пропуск {sig.Symbol}: недостаточно средств на {buyBook.Exchange}");
                    return;
                }
            }

            string key = $"{sig.Symbol}_{buyBook.Exchange}_{sellBook.Exchange}";
            if (_trades.ContainsKey(key)) return;
            if (_trades.Count >= _config.Settings.MaxConcurrentPositions) return;
            if (_cooldowns.TryGetValue(key, out var cd) && (DateTime.UtcNow - cd).TotalMinutes < CooldownMinutes) return;

            decimal qty = _config.Settings.TradeAmount / liveBuyPrice;

            var buyLeg = await _executor.PlaceLimitOrder(buyBook.Exchange, sig.Symbol, OrderSide.Buy, liveBuyPrice, qty);
            var sellLeg = await _executor.PlaceLimitOrder(sellBook.Exchange, sig.Symbol, OrderSide.Sell, liveSellPrice, qty);

            _trades[key] = new ActiveTrade
            {
                Signal = sig,
                BuyLeg = buyLeg,
                SellLeg = sellLeg,
                BuyExchange = buyBook.Exchange,
                SellExchange = sellBook.Exchange,
                Qty = qty,
                StartUtc = DateTime.UtcNow,
                LiveBuyPrice = liveBuyPrice,
                LiveSellPrice = liveSellPrice,
                LiveEdge = liveEdge
            };

            ConsoleLogger.Info($"[ExecBot] Ордера по ЖИВОМУ стакану (только биржи с ключами): {sig.Symbol} buy@{buyBook.Exchange}={liveBuyPrice:F4} sell@{sellBook.Exchange}={liveSellPrice:F4} liveEdge={liveEdge:F3}% (buy={buyLeg.Status}, sell={sellLeg.Status})");
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[ExecBot ERROR] OnTradeSignal: {ex.Message}");
        }
    }

    private async Task CheckActiveTrades()
    {
        var done = new List<string>();
        foreach (var kvp in _trades.ToList())
        {
            var t = kvp.Value;
            var buyStatus = _executor.GetOrderStatus(t.BuyLeg.Exchange, t.BuyLeg.Id);
            var sellStatus = _executor.GetOrderStatus(t.SellLeg.Exchange, t.SellLeg.Id);

            bool bothFilled = buyStatus == OrderStatus.Filled && sellStatus == OrderStatus.Filled;
            bool oneFilled = (buyStatus == OrderStatus.Filled && sellStatus != OrderStatus.Filled) ||
                             (sellStatus == OrderStatus.Filled && buyStatus != OrderStatus.Filled);
            bool timedOut = (DateTime.UtcNow - t.StartUtc).TotalSeconds > _config.Settings.FillTimeoutSeconds;

            if (bothFilled)
            {
                await LogAndClose(t, "FILLED", false);
                done.Add(kvp.Key);
            }
            else if (oneFilled && timedOut)
            {
                if (buyStatus != OrderStatus.Filled) await _executor.CancelOrder(t.BuyLeg.Exchange, t.BuyLeg.Id);
                if (sellStatus != OrderStatus.Filled) await _executor.CancelOrder(t.SellLeg.Exchange, t.SellLeg.Id);
                await LogAndClose(t, "ONE_LEG_UNWOUND", true);
                done.Add(kvp.Key);
            }
            else if (timedOut)
            {
                await _executor.CancelOrder(t.BuyLeg.Exchange, t.BuyLeg.Id);
                await _executor.CancelOrder(t.SellLeg.Exchange, t.SellLeg.Id);
                await LogAndClose(t, "NO_FILL", false);
                done.Add(kvp.Key);
            }
        }

        foreach (var k in done) _trades.Remove(k, out _);
    }

    private async Task LogAndClose(ActiveTrade t, string status, bool unwind)
    {
        decimal buyFee = t.Qty * t.LiveBuyPrice * _executor.GetFeePct(t.BuyExchange, unwind ? OrderType.Taker : OrderType.Maker, OrderSide.Buy);
        decimal sellFee = t.Qty * t.LiveSellPrice * _executor.GetFeePct(t.SellExchange, unwind ? OrderType.Taker : OrderType.Maker, OrderSide.Sell);
        decimal fees = buyFee + sellFee;

        decimal net;
        if (status == "FILLED")
            net = t.Qty * (t.LiveSellPrice - t.LiveBuyPrice) - fees;
        else if (status == "ONE_LEG_UNWOUND")
            net = -fees;
        else
            net = 0;

        decimal netPct = net / _config.Settings.TradeAmount * 100m;

        if (status == "FILLED") { Interlocked.Increment(ref _filled); _totalPnl += net; }
        else if (status == "ONE_LEG_UNWOUND") { Interlocked.Increment(ref _unwound); _totalPnl += net; }
        else if (status == "NO_FILL") { Interlocked.Increment(ref _noFill); }

        // Обновление виртуальных балансов после успешной сделки
        if (status == "FILLED" && _balanceManager != null)
        {
            _balanceManager.UpdateBalancesAfterTrade(
                t.BuyExchange, t.SellExchange, t.Signal.Symbol,
                t.Qty, t.LiveBuyPrice, t.LiveSellPrice);
        }

        var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff};{t.Signal.Type};{t.Signal.Symbol};" +
                   $"{t.BuyExchange};{t.SellExchange};" +
                   $"{t.LiveBuyPrice:F4};{t.LiveSellPrice:F4};{t.Qty:F4};{t.LiveEdge:F3};" +
                   $"{fees / _config.Settings.TradeAmount * 100m:F3};{net:+0.00;-0.00};{netPct:+0.000;-0.000};{status}";

        await _lock.WaitAsync();
        try { await _csvWriter.WriteLineAsync(line); }
        finally { _lock.Release(); }

        if (status == "FILLED")
        {
            ConsoleLogger.Success($"+ [{DateTime.UtcNow:HH:mm:ss}] {t.Signal.Symbol} {t.BuyExchange}->{t.SellExchange} liveEdge={t.LiveEdge:F2}% PnL=${net:+0.00;-0.00} ({netPct:+0.000}%)");
            await _notifier.SendInfoAsync($"Сделка FILLED\n{t.Signal.Symbol}\n{t.BuyExchange} -> {t.SellExchange}\nEdge: {t.LiveEdge:F2}%\nPnL: ${net:+0.00}");
        }
        else if (status == "ONE_LEG_UNWOUND")
        {
            ConsoleLogger.Warning($"! [{DateTime.UtcNow:HH:mm:ss}] {t.Signal.Symbol} РАЗНОЖКА ({t.BuyExchange}->{t.SellExchange}), PnL=${net:+0.00;-0.00}");
            await _notifier.SendWarningAsync($"РАЗНОЖКА (UNWOUND)\n{t.Signal.Symbol}\n{t.BuyExchange} -> {t.SellExchange}\nPnL: ${net:+0.00}");
        }

        string key = $"{t.Signal.Symbol}_{t.BuyExchange}_{t.SellExchange}";
        _cooldowns[key] = DateTime.UtcNow;
    }

    public Task StartTradingAsync() { _isTrading = true; _isPaused = false; return Task.CompletedTask; }
    public Task StopTradingAsync() { _isTrading = false; return Task.CompletedTask; }
    public Task PauseTradingAsync() { _isPaused = true; return Task.CompletedTask; }
    public Task ResumeTradingAsync() { _isPaused = false; return Task.CompletedTask; }
    public Task<BotStatus> GetStatusAsync() => Task.FromResult(new BotStatus
    {
        IsRunning = _isTrading,
        IsPaused = _isPaused,
        ActiveConnections = _engine.Books.Count,
        LastHeartbeat = DateTime.UtcNow
    });
    public Task<BotStatistics> GetStatisticsAsync() => Task.FromResult(new BotStatistics
    {
        FilledTrades = (int)_filled,
        UnwoundTrades = (int)_unwound,
        TotalPnL = _totalPnl
    });

    /// <summary>
    /// Проверяет, можно ли торговать на бирже.
    /// Учитывает явный флаг tradingEnabled из конфига.
    /// Наличие API-ключа тоже проверяется (для live-режима).
    /// </summary>
    private bool IsTradable(string exchange)
    {
        // 1. Проверяем явный флаг торговли
        if (_config.TradingEnabled != null && _config.TradingEnabled.TryGetValue(exchange, out var enabled))
        {
            if (!enabled) return false;
        }

        // 2. В live-режиме дополнительно проверяем наличие ключа
        if (_config.Mode.Equals("live", StringComparison.OrdinalIgnoreCase))
        {
            if (_config.ApiKeys == null) return false;
            if (!_config.ApiKeys.TryGetValue(exchange, out var keyConfig)) return false;
            return !string.IsNullOrWhiteSpace(keyConfig?.Key);
        }

        // 3. В paper-режиме достаточно флага tradingEnabled
        return true;
    }

    private class ActiveTrade
    {
        public TradeSignal Signal = new TradeSignal();
        public OrderHandle BuyLeg = new OrderHandle();
        public OrderHandle SellLeg = new OrderHandle();
        public string BuyExchange = "";
        public string SellExchange = "";
        public decimal Qty;
        public DateTime StartUtc;
        public decimal LiveBuyPrice;
        public decimal LiveSellPrice;
        public decimal LiveEdge;
    }
}