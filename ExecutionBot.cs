// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: ExecutionBot.cs
// Version: 1.0.0
// Description: Модуль исполнения сделок. Проверка API-ключей в live-режиме.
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
    private readonly Dictionary<string, ActiveTrade> _trades = new();
    private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

    private readonly Dictionary<string, DateTime> _cooldowns = new();
    private const int CooldownMinutes = 5;

    private long _filled, _unwound, _noFill, _stale, _skippedNoKey;
    private decimal _totalPnl;
    private bool _isTrading = true;
    private bool _isPaused;

    public ExecutionBot(MarketDataEngine engine, IExchangeExecutor executor, INotificationService notifier, BotConfig config, string outputDir)
    {
        _engine = engine;
        _executor = executor;
        _notifier = notifier;
        _config = config;
        Directory.CreateDirectory(outputDir);
        _csvPath = Path.Combine(outputDir, $"execution_results_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await File.WriteAllTextAsync(_csvPath,
            "Timestamp;Type;Symbol;BuyEx;SellEx;BuyPrice;SellPrice;Qty;EdgePct;FeesPct;NetPnlUsd;NetPnlPct;Status\r\n", ct);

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
        catch (OperationCanceledException)
        {
            ConsoleLogger.Info($"\n[ExecutionBot] Итог: FILLED={_filled}, UNWOUND={_unwound}, NO_FILL={_noFill}, STALE={_stale}, ПРОПУЩЕНО(НЕТ КЛЮЧЕЙ)={_skippedNoKey}, PnL=${_totalPnl:+0.00;-0.00}");
        }
    }

    public async void OnTradeSignal(TradeSignal sig)
    {
        try
        {
            if (!_isTrading || _isPaused) return;
            if (!_engine.IsReady) return;
            if (sig.Type != "XSPREAD") return;
            if (sig.BuyExchange == sig.SellExchange) return;

            // === ПРОВЕРКА API-КЛЮЧЕЙ (только в live-режиме) ===
            if (_config.Mode.Equals("live", StringComparison.OrdinalIgnoreCase))
            {
                bool hasBuyKey = _config.ApiKeys != null &&
                                 _config.ApiKeys.TryGetValue(sig.BuyExchange, out var buyKey) &&
                                 !string.IsNullOrEmpty(buyKey?.Key);

                bool hasSellKey = _config.ApiKeys != null &&
                                  _config.ApiKeys.TryGetValue(sig.SellExchange, out var sellKey) &&
                                  !string.IsNullOrEmpty(sellKey?.Key);

                if (!hasBuyKey || !hasSellKey)
                {
                    Interlocked.Increment(ref _skippedNoKey);
                    ConsoleLogger.Debug($"[ExecBot] Пропуск {sig.Symbol} {sig.BuyExchange}->{sig.SellExchange}: нет API-ключа");
                    return;
                }
            }
            // ====================================================

            var snapshot = _engine.GetMarketSnapshot(sig.Symbol);
            if (snapshot == null || snapshot.Count < _config.Settings.MinExchangesPerSymbol)
            {
                Interlocked.Increment(ref _stale);
                return;
            }

            var buyBook = snapshot.FirstOrDefault(s => s.Exchange == sig.BuyExchange);
            var sellBook = snapshot.FirstOrDefault(s => s.Exchange == sig.SellExchange);
            if (buyBook == null || sellBook == null)
            {
                Interlocked.Increment(ref _stale);
                return;
            }

            decimal liveBuyPrice = buyBook.Ask;
            decimal liveSellPrice = sellBook.Bid;
            decimal liveEdge = (liveSellPrice - liveBuyPrice) / liveBuyPrice * 100m;

            if (liveEdge < _config.Settings.MinEdgePct)
            {
                Interlocked.Increment(ref _stale);
                ConsoleLogger.Debug($"- [{DateTime.UtcNow:HH:mm:ss:fff}] {sig.Symbol} STALE: сигнал edge={sig.EdgePct:F3}% -> живой edge={liveEdge:F3}%");
                return;
            }

            string key = $"{sig.Symbol}_{sig.BuyExchange}_{sig.SellExchange}";
            if (_trades.ContainsKey(key)) return;
            if (_trades.Count >= _config.Settings.MaxConcurrentPositions) return;
            if (_cooldowns.TryGetValue(key, out var cd) && (DateTime.UtcNow - cd).TotalMinutes < CooldownMinutes) return;

            decimal qty = _config.Settings.TradeAmount / liveBuyPrice;

            var buyLeg = await _executor.PlaceLimitOrder(sig.BuyExchange, sig.Symbol, OrderSide.Buy, liveBuyPrice, qty);
            var sellLeg = await _executor.PlaceLimitOrder(sig.SellExchange, sig.Symbol, OrderSide.Sell, liveSellPrice, qty);

            _trades[key] = new ActiveTrade
            {
                Signal = sig,
                BuyLeg = buyLeg,
                SellLeg = sellLeg,
                Qty = qty,
                StartUtc = DateTime.UtcNow,
                LiveBuyPrice = liveBuyPrice,
                LiveSellPrice = liveSellPrice,
                LiveEdge = liveEdge
            };

            ConsoleLogger.Info($"[ExecBot] Ордера по ЖИВОМУ стакану: {sig.Symbol} buy@{liveBuyPrice:F4} sell@{liveSellPrice:F4} liveEdge={liveEdge:F3}% (buy={buyLeg.Status}, sell={sellLeg.Status})");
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
            bool buyFilled = buyStatus == OrderStatus.Filled;
            bool sellFilled = sellStatus == OrderStatus.Filled;
            var elapsed = (DateTime.UtcNow - t.StartUtc).TotalSeconds;

            if (buyFilled && sellFilled)
            {
                await LogAndClose(t, "FILLED", unwind: false);
                done.Add(kvp.Key);
            }
            else if (elapsed >= _config.Settings.FillTimeoutSeconds)
            {
                if (buyFilled || sellFilled)
                {
                    await _executor.CancelOrder(t.BuyLeg.Exchange, t.BuyLeg.Id);
                    await _executor.CancelOrder(t.SellLeg.Exchange, t.SellLeg.Id);
                    if (buyFilled)
                        await _executor.PlaceMarketOrder(t.BuyLeg.Exchange, t.BuyLeg.Symbol, OrderSide.Sell, t.Qty);
                    else
                        await _executor.PlaceMarketOrder(t.SellLeg.Exchange, t.SellLeg.Symbol, OrderSide.Buy, t.Qty);
                    await LogAndClose(t, "ONE_LEG_UNWOUND", unwind: true);
                }
                else
                {
                    await _executor.CancelOrder(t.BuyLeg.Exchange, t.BuyLeg.Id);
                    await _executor.CancelOrder(t.SellLeg.Exchange, t.SellLeg.Id);
                    await LogAndClose(t, "NO_FILL", unwind: false);
                }
                done.Add(kvp.Key);
            }
        }
        foreach (var k in done) _trades.Remove(k);
    }

    private async Task LogAndClose(ActiveTrade t, string status, bool unwind)
    {
        var sig = t.Signal;
        decimal gross = t.Qty * (t.LiveSellPrice - t.LiveBuyPrice);
        decimal buyFee = t.Qty * t.LiveBuyPrice * _executor.GetFeePct(sig.BuyExchange, unwind ? OrderType.Taker : OrderType.Maker, OrderSide.Buy);
        decimal sellFee = t.Qty * t.LiveSellPrice * _executor.GetFeePct(sig.SellExchange, unwind ? OrderType.Taker : OrderType.Maker, OrderSide.Sell);
        decimal fees = buyFee + sellFee;
        decimal net = unwind ? -fees : gross - fees;
        decimal netPct = net / _config.Settings.TradeAmount * 100m;

        switch (status)
        {
            case "FILLED": Interlocked.Increment(ref _filled); break;
            case "ONE_LEG_UNWOUND": Interlocked.Increment(ref _unwound); break;
            case "NO_FILL": Interlocked.Increment(ref _noFill); break;
        }
        _totalPnl += net;

        var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff};{sig.Type};{sig.Symbol};{sig.BuyExchange};{sig.SellExchange};" +
                   $"{t.LiveBuyPrice:F4};{t.LiveSellPrice:F4};{t.Qty:F4};{t.LiveEdge:F3};{fees / _config.Settings.TradeAmount * 100m:F3};{net:+0.00;-0.00};{netPct:+0.000;-0.000};{status}";

        await _lock.WaitAsync();
        try { await File.AppendAllTextAsync(_csvPath, line + "\r\n"); }
        finally { _lock.Release(); }

        if (status == "FILLED")
        {
            ConsoleLogger.Success($"+ [{DateTime.UtcNow:HH:mm:ss}] {sig.Symbol} {sig.BuyExchange}->{sig.SellExchange} liveEdge={t.LiveEdge:F2}% PnL=${net:+0.00;-0.00} ({netPct:+0.000}%)");
            await _notifier.SendInfoAsync($"Сделка FILLED | {sig.Symbol} | {sig.BuyExchange} -> {sig.SellExchange} | Edge: {t.LiveEdge:F2}% | PnL: ${net:+0.00}");
        }
        else if (status == "ONE_LEG_UNWOUND")
        {
            ConsoleLogger.Warning($"! [{DateTime.UtcNow:HH:mm:ss}] {sig.Symbol} РАЗНОЖКА, PnL=${net:+0.00;-0.00}");
            await _notifier.SendWarningAsync($"РАЗНОЖКА (UNWOUND)\n{sig.Symbol}\nPnL: ${net:+0.00}");
        }

        string key = $"{sig.Symbol}_{sig.BuyExchange}_{sig.SellExchange}";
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

    private class ActiveTrade
    {
        public TradeSignal Signal = new TradeSignal();
        public OrderHandle BuyLeg = new OrderHandle();
        public OrderHandle SellLeg = new OrderHandle();
        public decimal Qty;
        public DateTime StartUtc;
        public decimal LiveBuyPrice;
        public decimal LiveSellPrice;
        public decimal LiveEdge;
    }
}