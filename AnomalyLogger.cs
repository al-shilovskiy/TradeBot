// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: AnomalyLogger.cs
// Version: 1.0.0
// Description: Модуль обнаружения аномалий и генерации торговых сигналов.
// ============================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

public class AnomalyLogger
{
    private readonly MarketDataEngine _engine;
    private readonly BotConfig _config;
    private readonly string _csvPath;
    private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

    private readonly Dictionary<string, decimal> _emaZ = new();
    private readonly Dictionary<string, DateTime> _liveSignals = new();
    private readonly Dictionary<string, DateTime> _xspreadCooldowns = new();

    public event Action<TradeSignal>? OnTradeSignal;

    public AnomalyLogger(MarketDataEngine engine, BotConfig config, string outputDir)
    {
        _engine = engine;
        _config = config;
        Directory.CreateDirectory(outputDir);
        _csvPath = Path.Combine(outputDir, $"anomalies_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await File.WriteAllTextAsync(_csvPath, "Timestamp;Type;Symbol;Ex1;Ex2;Detail\r\n", ct);
        ConsoleLogger.Info($"[AnomalyLogger] Запущен. Файл: {_csvPath}");
        ConsoleLogger.Info($"  Порог XSPREAD: {_config.Settings.XSpreadThreshold}%, мин.отклонение: {_config.Settings.MinDeviationPct}%, Z-open: {_config.Settings.ZScoreThreshold}\n");

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct);
                await ScanAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            ConsoleLogger.Info($"[AnomalyLogger] Остановлен. Открытых сигналов: {_liveSignals.Count}");
        }
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        if (!_engine.IsReady) return;

        foreach (var symbol in _engine.AvailableSymbols)
        {
            var snapshot = _engine.GetMarketSnapshot(symbol);
            if (snapshot == null || snapshot.Count < _config.Settings.MinExchangesPerSymbol) continue;

            var prices = snapshot.Select(s => s.Price).ToList();
            decimal median = Median(prices);
            decimal stdDev = StdDev(prices, median);
            if (stdDev <= 0) continue;

            decimal bestBid = snapshot.Max(s => s.Bid);
            decimal bestAsk = snapshot.Min(s => s.Ask);
            decimal crossSpread = (bestAsk - bestBid) / bestBid * 100m;

            var bidEx = snapshot.First(s => s.Bid == bestBid).Exchange;
            var askEx = snapshot.First(s => s.Ask == bestAsk).Exchange;

            if (crossSpread < _config.Settings.XSpreadThreshold && bidEx != askEx)
            {
                await WriteXSpreadAsync(ct, symbol, bidEx, askEx, bestBid, bestAsk, crossSpread);
            }

            foreach (var s in snapshot)
            {
                string emaKey = $"{symbol}_{s.Exchange}";
                decimal z = (s.Price - median) / stdDev;

                _emaZ.TryGetValue(emaKey, out var ema);
                _emaZ[emaKey] = ema * (1 - _config.Settings.EmaAlpha) + z * _config.Settings.EmaAlpha;

                decimal zNorm = z - _emaZ[emaKey];
                decimal devPct = (s.Price - median) / median * 100m;

                if (Math.Abs(zNorm) >= _config.Settings.ZScoreThreshold && Math.Abs(devPct) >= _config.Settings.MinDeviationPct)
                {
                    string dir = zNorm > 0 ? "O" : "U";
                    string sigKey = $"{symbol}_{s.Exchange}_{dir}";

                    if (!_liveSignals.ContainsKey(sigKey))
                    {
                        _liveSignals[sigKey] = DateTime.UtcNow;
                        await WriteAsync(ct, "SIG_OPEN", symbol, s.Exchange, "-",
                            $"z={z:F2} ema={_emaZ[emaKey]:F2} zNorm={zNorm:F2} dev={devPct:+0.000;-0.000}%");
                        ConsoleLogger.Debug($": [{DateTime.UtcNow:HH:mm:ss}] SIG_OPEN {symbol} {s.Exchange} {dir} zNorm={zNorm:F2} dev={devPct:+0.000}%");
                    }
                }
            }

            decimal closeThreshold = _config.Settings.ZScoreThreshold - 0.5m;
            var deadKeys = new List<string>();
            foreach (var kvp in _liveSignals)
            {
                if (!kvp.Key.StartsWith(symbol + "_")) continue;

                var parts = kvp.Key.Split('_');
                string sigSymbol = parts[0];
                string sigEx = parts[1];
                string sigDir = parts[2];

                var s = snapshot.FirstOrDefault(x => x.Exchange == sigEx);
                if (s == null)
                {
                    deadKeys.Add(kvp.Key);
                    continue;
                }

                decimal z = (s.Price - median) / stdDev;
                string emaKey = $"{sigSymbol}_{sigEx}";
                _emaZ.TryGetValue(emaKey, out var ema);
                decimal zNorm = z - ema;

                if (Math.Abs(zNorm) < closeThreshold)
                {
                    deadKeys.Add(kvp.Key);
                    var dur = (DateTime.UtcNow - kvp.Value).TotalSeconds;
                    await WriteAsync(ct, "SIG_CLOSE", sigSymbol, sigEx, sigDir, $"lived={dur:F0}s");
                    ConsoleLogger.Debug($": [{DateTime.UtcNow:HH:mm:ss}] SIG_CLOSE {sigSymbol} {sigEx} {sigDir} lived={dur:F0}s");
                }
            }

            foreach (var k in deadKeys) _liveSignals.Remove(k);
        }
    }

    private async Task WriteXSpreadAsync(CancellationToken ct, string symbol, string bidEx, string askEx, decimal bestBid, decimal bestAsk, decimal crossSpread)
    {
        string xKey = $"{symbol}_{askEx}_{bidEx}";
        if (_xspreadCooldowns.TryGetValue(xKey, out var lastTime) &&
            (DateTime.UtcNow - lastTime).TotalSeconds < _config.Settings.DedupSeconds)
            return;
        _xspreadCooldowns[xKey] = DateTime.UtcNow;

        decimal edge = -crossSpread;

        // Ex1 = BuyExchange (askEx), Ex2 = SellExchange (bidEx) — теперь согласовано
        await WriteAsync(ct, "XSPREAD", symbol, askEx, bidEx,
            $"buy@{askEx}={bestAsk:F4} sell@{bidEx}={bestBid:F4} edge=+{edge:F3}%");

        ConsoleLogger.Success($"? [{DateTime.UtcNow:HH:mm:ss}] {symbol}: {askEx} -> {bidEx} buy@{bestAsk:F4} sell@{bestBid:F4} edge=+{edge:F3}%");

        OnTradeSignal?.Invoke(new TradeSignal
        {
            Type = "XSPREAD",
            Symbol = symbol,
            BuyExchange = askEx,   // ← ИСПРАВЛЕНО: покупаем там, где ask минимален
            SellExchange = bidEx,  // ← ИСПРАВЛЕНО: продаём там, где bid максимален
            BuyPrice = bestAsk,
            SellPrice = bestBid,
            EdgePct = edge,
            Timestamp = DateTime.UtcNow
        });
    }

    private async Task WriteAsync(CancellationToken ct, string type, string symbol, string ex1, string ex2, string detail)
    {
        await _lock.WaitAsync();
        try
        {
            await File.AppendAllTextAsync(_csvPath,
                $"{DateTime.UtcNow:HH:mm:ss.fff};{type};{symbol};{ex1};{ex2};{detail}\r\n", ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    private static decimal Median(List<decimal> v)
    {
        var s = v.OrderBy(x => x).ToList();
        int m = s.Count / 2;
        return s.Count % 2 == 0 ? (s[m - 1] + s[m]) / 2m : s[m];
    }

    private static decimal StdDev(List<decimal> v, decimal median)
    {
        return (decimal)Math.Sqrt((double)(v.Sum(x => (x - median) * (x - median)) / v.Count));
    }
}