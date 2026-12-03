// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: AnalysisLogger.cs
// Version: 1.3.0
// Description: Модуль логирования анализа рынка.
//              Записывает heartbeat, сигналы и цены для анализа mean reversion.
// ============================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TradeBot.Core;

public class AnalysisLogger
{
    private readonly MarketDataEngine _engine;
    private readonly BotConfig _config;
    private readonly string _csvPath;
    private StreamWriter _writer;
    private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);
    private int _heartbeatCounter = 0;
    private const int HeartbeatInterval = 300; // каждые 5 минут (300 секунд)

    public AnalysisLogger(MarketDataEngine engine, BotConfig config, string outputDir)
    {
        _engine = engine;
        _config = config;
        Directory.CreateDirectory(outputDir);
        _csvPath = Path.Combine(outputDir, $"analysis_log_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
    }

    public async Task InitHeaderAsync(CancellationToken ct)
    {
        var fs = new FileStream(_csvPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(fs, System.Text.Encoding.UTF8) { AutoFlush = true };
        await _writer.WriteLineAsync("Timestamp;EventType;Symbol;SignalExchange;Direction;Price_Signal;Avg_Price_Others;Deviation_Pct;Lived_Seconds");
        ConsoleLogger.Info($"[AnalysisLogger] Запущен. Файл: {_csvPath}");
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1000, ct);
                    await LogAnalysisAsync(ct);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    ConsoleLogger.Error($"[AnalysisLogger Error] {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            ConsoleLogger.Info("[AnalysisLogger] Остановлен.");
        }
        finally
        {
            try
            {
                if (_writer != null)
                {
                    await _writer.FlushAsync();
                    _writer.Dispose();
                }
            }
            catch { }
        }
    }

    private async Task LogAnalysisAsync(CancellationToken ct)
    {
        if (!_engine.IsReady) return;

        _heartbeatCounter++;

        foreach (var symbol in _engine.AvailableSymbols)
        {
            var snapshot = _engine.GetMarketSnapshot(symbol);
            if (snapshot == null || snapshot.Count < _config.Settings.MinExchangesPerSymbol) continue;

            var prices = snapshot.Select(s => s.Price).ToList();
            decimal median = Median(prices);
            decimal stdDev = StdDev(prices, median);

            if (stdDev == 0) continue;

            // Heartbeat для BTC каждые 5 минут
            if (symbol == "BTC" && _heartbeatCounter % HeartbeatInterval == 0)
            {
                await WriteHeartbeatAsync(ct, symbol, snapshot);
            }

            // Проверяем аномалии
            foreach (var s in snapshot)
            {
                decimal z = (s.Price - median) / stdDev;
                string emaKey = $"{symbol}_{s.Exchange}";

                if (!_emaZ.ContainsKey(emaKey))
                    _emaZ[emaKey] = z;

                decimal ema = _emaZ[emaKey];
                _emaZ[emaKey] = ema + _config.Settings.EmaAlpha * (z - ema);

                decimal zNorm = z - ema;
                decimal devPct = ((s.Price - median) / median) * 100m;

                if (Math.Abs(zNorm) >= _config.Settings.ZScoreThreshold && Math.Abs(devPct) >= _config.Settings.MinDeviationPct)
                {
                    string dir = zNorm > 0 ? "O" : "U";
                    string sigKey = $"{symbol}_{s.Exchange}_{dir}";

                    if (!_liveSignals.ContainsKey(sigKey))
                    {
                        _liveSignals[sigKey] = DateTime.UtcNow;
                        await LogSignalOpenAsync(ct, symbol, s.Exchange, dir, z, zNorm, devPct);
                    }
                }
            }
        }

        // Проверяем закрытие сигналов
        await CheckSignalCloseAsync(ct);
    }

    private readonly Dictionary<string, decimal> _emaZ = new();
    private readonly Dictionary<string, DateTime> _liveSignals = new();

    private async Task WriteHeartbeatAsync(CancellationToken ct, string symbol, List<ExchangeBookData> snapshot)
    {        
        try
        {
            var btcBook = snapshot.FirstOrDefault(s => s.Exchange == "Bybit");
            if (btcBook == null) return;

            var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff};H;{symbol};-;-;{btcBook.Price:F2};0;0;0";

            await _lock.WaitAsync(ct);
            try { await _writer.WriteLineAsync(line); }
            finally { _lock.Release(); }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[AnalysisLogger] Ошибка в WriteHeartbeatAsync: {ex.Message}");
        }
    }

    private async Task LogSignalOpenAsync(CancellationToken ct, string symbol, string exchange, string direction, decimal zScore, decimal zNorm, decimal devPct)
    {
        try
        {
            var snapshot = _engine.GetMarketSnapshot(symbol);
            if (snapshot == null || snapshot.Count == 0) return;

            var signalBook = snapshot.FirstOrDefault(s => s.Exchange == exchange);
            if (signalBook == null) return;

            decimal signalPrice = direction == "O" ? signalBook.Ask : signalBook.Bid;

            var otherBooks = snapshot.Where(s => s.Exchange != exchange).ToList();
            if (otherBooks.Count == 0) return;

            decimal avgPrice = otherBooks.Average(s => direction == "O" ? s.Ask : s.Bid);
            decimal deviationPct = ((signalPrice - avgPrice) / avgPrice) * 100m;

            var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff};S;{symbol};{exchange};{direction};" +
                       $"{signalPrice:F6};{avgPrice:F6};{deviationPct:+0.000;-0.000};0";

            await _lock.WaitAsync(ct);
            try { await _writer.WriteLineAsync(line); }
            finally { _lock.Release(); }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[AnalysisLogger] Ошибка в LogSignalOpenAsync: {ex.Message}");
        }
    }

    private async Task CheckSignalCloseAsync(CancellationToken ct)
    {
        decimal closeThreshold = _config.Settings.ZScoreThreshold - 0.5m;
        var deadKeys = new List<string>();

        foreach (var kvp in _liveSignals)
        {
            if (!kvp.Key.Contains('_')) continue;

            var parts = kvp.Key.Split('_');
            if (parts.Length < 3) continue;

            string sigSymbol = parts[0];
            string sigEx = parts[1];
            string sigDir = parts[2];

            var snapshot = _engine.GetMarketSnapshot(sigSymbol);
            if (snapshot == null) continue;

            var sigBook = snapshot.FirstOrDefault(s => s.Exchange == sigEx);
            if (sigBook == null) continue;

            var prices = snapshot.Select(s => s.Price).ToList();
            decimal median = Median(prices);
            decimal stdDev = StdDev(prices, median);

            if (stdDev == 0) continue;

            decimal z = (sigBook.Price - median) / stdDev;
            string emaKey = $"{sigSymbol}_{sigEx}";

            if (!_emaZ.ContainsKey(emaKey)) continue;

            decimal ema = _emaZ[emaKey];
            decimal zNorm = z - ema;

            if (Math.Abs(zNorm) < closeThreshold)
            {
                deadKeys.Add(kvp.Key);
                var dur = (DateTime.UtcNow - kvp.Value).TotalSeconds;

                await LogSignalCloseAsync(ct, sigSymbol, sigEx, sigDir, (int)dur);
            }
        }

        foreach (var k in deadKeys) _liveSignals.Remove(k);
    }

    private async Task LogSignalCloseAsync(CancellationToken ct, string symbol, string exchange, string direction, int livedSeconds)
    {
        try
        {
            var snapshot = _engine.GetMarketSnapshot(symbol);
            if (snapshot == null || snapshot.Count == 0) return;

            var signalBook = snapshot.FirstOrDefault(s => s.Exchange == exchange);
            if (signalBook == null) return;

            decimal signalPrice = direction == "O" ? signalBook.Ask : signalBook.Bid;

            var otherBooks = snapshot.Where(s => s.Exchange != exchange).ToList();
            if (otherBooks.Count == 0) return;

            decimal avgPrice = otherBooks.Average(s => direction == "O" ? s.Ask : s.Bid);
            decimal deviationPct = ((signalPrice - avgPrice) / avgPrice) * 100m;

            var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff};C;{symbol};{exchange};{direction};" +
                       $"{signalPrice:F6};{avgPrice:F6};{deviationPct:+0.000;-0.000};{livedSeconds}";

            await _lock.WaitAsync(ct);
            try { await _writer.WriteLineAsync(line); }
            finally { _lock.Release(); }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[AnalysisLogger] Ошибка в LogSignalCloseAsync: {ex.Message}");
        }
    }

    private static decimal Median(List<decimal> v)
    {
        var s = v.OrderBy(x => x).ToList();
        int m = s.Count / 2;
        return s.Count % 2 == 0 ? (s[m - 1] + s[m]) / 2m : s[m];
    }

    private static decimal StdDev(List<decimal> v, decimal mean)
    {
        if (v.Count < 2) return 0;
        decimal sum = v.Sum(x => (x - mean) * (x - mean));
        return (decimal)Math.Sqrt((double)(sum / (v.Count - 1)));
    }
}