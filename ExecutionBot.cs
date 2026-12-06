// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: ExecutionBot.cs
// Version: 1.3.0
// Description: Модуль исполнения сделок. Фильтрация по API-ключам,
//              проверка балансов, поддержка виртуальных балансов.
//              Расширенное логирование причин пропуска сделок.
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

    // === Счётчики причин пропуска сделок (для анализа) ===
    private long _filled;
    private long _unwound;
    private long _noFill;
    private long _skippedNotReady;         // Движок не готов
    private long _skippedNotXSpread;       // Не XSPREAD сигнал
    private long _skippedMinExchanges;     // Недостаточно бирж в снапшоте
    private long _skippedNoKey;            // Нет API-ключей на нужных биржах
    private long _skippedSameExchange;     // Покупка и продажа на одной бирже
    private long _skippedLowEdge;          // Edge ниже минимума (STALE)
    private long _skippedNoUsdt;           // Недостаточно USDT на бирже покупки
    private long _skippedNoCoin;           // Недостаточно монеты на бирже продажи
    private long _skippedTooManyPos;       // Превышен лимит позиций
    private long _skippedCooldown;         // Cooldown не истёк
    private long _skippedPaused;           // Торговля на паузе

    private decimal _totalPnl;
    private bool _isTrading = true;
    private bool _isPaused;
    private BalanceManager _balanceManager;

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

        var withKeys = _config.ApiKeys?
            .Where(kvp => !string.IsNullOrWhiteSpace(kvp.Value?.Key))
            .Select(kvp => kvp.Key)
            .ToList() ?? new List<string>();
        ConsoleLogger.Info($"[ExecutionBot] Биржи с API-ключами (торгуемые): {(withKeys.Count > 0 ? string.Join(", ", withKeys) : "НЕТ — торговля будет пропускаться")}");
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

            LogFinalStatistics();
        }
    }

    public async void OnTradeSignal(TradeSignal sig)
    {
        try
        {
            // === Проверка готовности системы ===
            if (!_isTrading)
            {
                Interlocked.Increment(ref _skippedPaused);
                return;
            }
            if (_isPaused)
            {
                Interlocked.Increment(ref _skippedPaused);
                return;
            }
            if (!_engine.IsReady)
            {
                Interlocked.Increment(ref _skippedNotReady);
                return;
            }
            if (sig.Type != "XSPREAD")
            {
                Interlocked.Increment(ref _skippedNotXSpread);
                return;
            }

            var snapshot = _engine.GetMarketSnapshot(sig.Symbol);
            if (snapshot == null || snapshot.Count < _config.Settings.MinExchangesPerSymbol)
            {
                Interlocked.Increment(ref _skippedMinExchanges);
                return;
            }

            // === Фильтрация только бирж с API-ключами ===
            var tradableBooks = snapshot
                .Where(s => HasApiKey(s.Exchange))
                .ToList();

            if (tradableBooks.Count < 2)
            {
                Interlocked.Increment(ref _skippedNoKey);
                ConsoleLogger.Debug($"[ExecBot] Пропуск {sig.Symbol}: найдено {tradableBooks.Count} бирж с ключами (нужно 2+)");
                return;
            }

            // Находим лучшую биржу для покупки (минимальный Ask среди торгуемых)
            var buyBook = tradableBooks.OrderBy(s => s.Ask).First();
            // Находим лучшую биржу для продажи (максимальный Bid среди торгуемых)
            var sellBook = tradableBooks.OrderByDescending(s => s.Bid).First();

            if (buyBook.Exchange == sellBook.Exchange)
            {
                Interlocked.Increment(ref _skippedSameExchange);
                return;
            }

            decimal liveBuyPrice = buyBook.Ask;
            decimal liveSellPrice = sellBook.Bid;
            decimal liveEdge = (liveSellPrice - liveBuyPrice) / liveBuyPrice * 100m;

            if (liveEdge < _config.Settings.MinEdgePct)
            {
                Interlocked.Increment(ref _skippedLowEdge);
                ConsoleLogger.Debug($"- [{DateTime.UtcNow:HH:mm:ss:fff}] {sig.Symbol} STALE: сигнал edge={sig.EdgePct:F3}% -> edge между торгуемыми биржами ({buyBook.Exchange}->{sellBook.Exchange})={liveEdge:F3}% < {_config.Settings.MinEdgePct}%");
                return;
            }

            // === Проверка достаточности балансов на обеих биржах ===
            decimal actualTradeAmount = _config.Settings.TradeAmount;
            decimal minTradeAmount = 10m;

            if (_balanceManager != null)
            {
                // 1. Проверяем USDT на бирже покупки и динамически уменьшаем объём
                var buyBalances = await _balanceManager.GetBalancesAsync(buyBook.Exchange);
                if (buyBalances != null && buyBalances.TryGetValue("USDT", out var availableUsdt))
                {
                    if (availableUsdt < minTradeAmount)
                    {
                        ConsoleLogger.Warning($"[ExecBot] Пропуск {sig.Symbol}: критически мало USDT на {buyBook.Exchange} ({availableUsdt:F2} < {minTradeAmount})");
                        Interlocked.Increment(ref _skippedNoUsdt);
                        return;
                    }

                    // Динамически уменьшаем объём сделки
                    if (availableUsdt < actualTradeAmount)
                    {
                        actualTradeAmount = availableUsdt * 0.95m;
                        ConsoleLogger.Info($"[ExecBot] {sig.Symbol}: объём сделки уменьшен с ${_config.Settings.TradeAmount:F2} до ${actualTradeAmount:F2} (доступно {availableUsdt:F2} USDT на {buyBook.Exchange})");
                    }
                }

                // 2. Проверяем монету на бирже продажи и динамически уменьшаем объём
                decimal requiredQty = actualTradeAmount / liveBuyPrice;
                var sellBalances = await _balanceManager.GetBalancesAsync(sellBook.Exchange);
                if (sellBalances != null && sellBalances.TryGetValue(sig.Symbol, out var availableCoin))
                {
                    decimal minRequiredQty = minTradeAmount / liveBuyPrice;

                    if (availableCoin < minRequiredQty)
                    {
                        ConsoleLogger.Warning($"[ExecBot] Пропуск {sig.Symbol}: критически мало {sig.Symbol} на {sellBook.Exchange} ({availableCoin:F6} < {minRequiredQty:F6})");
                        Interlocked.Increment(ref _skippedNoCoin);
                        return;
                    }

                    // Если монеты недостаточно для текущего объёма — уменьшаем объём
                    if (availableCoin < requiredQty)
                    {
                        decimal newTradeAmount = availableCoin * 0.95m * liveBuyPrice;
                        ConsoleLogger.Info($"[ExecBot] {sig.Symbol}: объём сделки уменьшен с ${actualTradeAmount:F2} до ${newTradeAmount:F2} (ограничено балансом {sig.Symbol} на {sellBook.Exchange}: {availableCoin:F6})");
                        actualTradeAmount = newTradeAmount;
                    }
                }
            }

            // === Проверка лимитов и cooldown ===
            string key = $"{sig.Symbol}_{buyBook.Exchange}_{sellBook.Exchange}";
            if (_trades.ContainsKey(key))
            {
                Interlocked.Increment(ref _skippedTooManyPos);
                return;
            }
            if (_trades.Count >= _config.Settings.MaxConcurrentPositions)
            {
                Interlocked.Increment(ref _skippedTooManyPos);
                ConsoleLogger.Debug($"[ExecBot] Пропуск {sig.Symbol}: превышен лимит позиций ({_trades.Count} >= {_config.Settings.MaxConcurrentPositions})");
                return;
            }
            if (_cooldowns.TryGetValue(key, out var cd) && (DateTime.UtcNow - cd).TotalMinutes < CooldownMinutes)
            {
                Interlocked.Increment(ref _skippedCooldown);
                return;
            }

            decimal qty = actualTradeAmount / liveBuyPrice;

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
            await _notifier.SendInfoAsync($"Сделка FILLED| {t.Signal.Symbol}| {t.BuyExchange} -> {t.SellExchange}| Edge: {t.LiveEdge:F2}%| PnL: ${net:+0.00}");
        }
        else if (status == "ONE_LEG_UNWOUND")
        {
            ConsoleLogger.Warning($"! [{DateTime.UtcNow:HH:mm:ss}] {t.Signal.Symbol} РАЗНОЖКА ({t.BuyExchange}->{t.SellExchange}), PnL=${net:+0.00;-0.00}");
            await _notifier.SendWarningAsync($"РАЗНОЖКА (UNWOUND)\n{t.Signal.Symbol}\n{t.BuyExchange} -> {t.SellExchange}\nPnL: ${net:+0.00}");
        }

        string key = $"{t.Signal.Symbol}_{t.BuyExchange}_{t.SellExchange}";
        _cooldowns[key] = DateTime.UtcNow;
    }

    /// <summary>
    /// Логирует итоговую статистику с детализацией причин пропусков.
    /// </summary>
    private void LogFinalStatistics()
    {
        long totalSkipped = _skippedNotReady + _skippedNotXSpread + _skippedMinExchanges +
                           _skippedNoKey + _skippedSameExchange + _skippedLowEdge +
                           _skippedNoUsdt + _skippedNoCoin + _skippedTooManyPos +
                           _skippedCooldown + _skippedPaused;

        ConsoleLogger.Info($"\n[ExecutionBot] === ИТОГОВАЯ СТАТИСТИКА ===");
        ConsoleLogger.Info($"  СДЕЛКИ:");
        ConsoleLogger.Info($"    FILLED (успешных)    = {_filled}");
        ConsoleLogger.Info($"    UNWOUND (разножка)   = {_unwound}");
        ConsoleLogger.Info($"    NO_FILL (таймаут)    = {_noFill}");
        ConsoleLogger.Info($"    ИТОГО сделок         = {_filled + _unwound + _noFill}");
        ConsoleLogger.Info($"  PnL: ${_totalPnl:+0.00;-0.00}");
        ConsoleLogger.Info($"  ПРОПУЩЕНО СИГНАЛОВ: {totalSkipped}");
        ConsoleLogger.Info($"    Системные причины:");
        ConsoleLogger.Info($"      Движок не готов    = {_skippedNotReady}");
        ConsoleLogger.Info($"      Не XSPREAD         = {_skippedNotXSpread}");
        ConsoleLogger.Info($"      Мин. бирж          = {_skippedMinExchanges}");
        ConsoleLogger.Info($"      Нет API-ключей     = {_skippedNoKey}");
        ConsoleLogger.Info($"      Одна биржа         = {_skippedSameExchange}");
        ConsoleLogger.Info($"      Торговля на паузе  = {_skippedPaused}");
        ConsoleLogger.Info($"    Торговые причины:");
        ConsoleLogger.Info($"      Низкий edge        = {_skippedLowEdge}  ← STALE");
        ConsoleLogger.Info($"      Нет USDT           = {_skippedNoUsdt}");
        ConsoleLogger.Info($"      Нет монеты         = {_skippedNoCoin}");
        ConsoleLogger.Info($"      Лимит позиций      = {_skippedTooManyPos}");
        ConsoleLogger.Info($"      Cooldown           = {_skippedCooldown}");

        // Анализ: какая причина доминирует?
        var reasons = new Dictionary<string, long>
        {
            { "LOW_EDGE", _skippedLowEdge },
            { "NO_USDT", _skippedNoUsdt },
            { "NO_COIN", _skippedNoCoin },
            { "MIN_EXCHANGES", _skippedMinExchanges },
            { "NO_KEY", _skippedNoKey },
            { "TOO_MANY_POS", _skippedTooManyPos },
            { "COOLDOWN", _skippedCooldown }
        };

        var topReason = reasons.Where(r => r.Value > 0).OrderByDescending(r => r.Value).FirstOrDefault();
        if (topReason.Value > 0)
        {
            double pct = (double)topReason.Value / Math.Max(totalSkipped, 1) * 100;
            ConsoleLogger.Warning($"\n[ExecutionBot] ⚠ ГЛАВНАЯ ПРИЧИНА ПРОПУСКОВ: {topReason.Key} ({topReason.Value} сигналов, {pct:F1}% от всех пропусков)");
        }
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
    /// Проверяет наличие API-ключа для биржи в конфигурации.
    /// </summary>
    private bool HasApiKey(string exchange)
    {
        if (_config.ApiKeys == null) return false;
        if (!_config.ApiKeys.TryGetValue(exchange, out var keyConfig)) return false;
        return !string.IsNullOrWhiteSpace(keyConfig?.Key);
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