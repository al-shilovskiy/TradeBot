// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: AnalysisLogger.cs
// Version: 1.0.0
// Description: 
// ============================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

public class AnalysisLogger
{
    private readonly MarketDataEngine _engine;
    private readonly BotConfig _config;
    private readonly string _csvPath;
    private readonly Dictionary<string, DateTime> _lastWrite = new();
    private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

    private DateTime _lastHeartbeat = DateTime.MinValue;

    public AnalysisLogger(MarketDataEngine engine, BotConfig config, string outputDir)
    {
        _engine = engine;
        _config = config;
        Directory.CreateDirectory(outputDir);
        _csvPath = Path.Combine(outputDir, $"analysis_log_{DateTime.Now:yyyyMMdd_HHmmss}.csv");

        _engine.OnArbSignal += OnSignal;
    }

    public async Task InitHeaderAsync(CancellationToken ct)
    {
        var header = "Timestamp;EventType;Symbol;SignalExchange;Direction;ZScore_Signal;" +
                     "ZScore_Bybit;ZScore_Mexc;ZScore_Bitget;ZScore_OKX;ZScore_BingX;" +
                     "Price_Bybit;Spread_Bybit;BidQty_Bybit;AskQty_Bybit;" +
                     "Price_Mexc;Spread_Mexc;BidQty_Mexc;AskQty_Mexc;" +
                     "Price_Bitget;Spread_Bitget;BidQty_Bitget;AskQty_Bitget;" +
                     "Price_OKX;Spread_OKX;BidQty_OKX;AskQty_OKX;" +
                     "Price_BingX;Spread_BingX;BidQty_BingX;AskQty_BingX;" +
                     "BestBid_All;BestAsk_All;CrossExchangeSpread";
        await File.WriteAllTextAsync(_csvPath, header + "\r\n", ct);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(5000, ct);

                if ((DateTime.UtcNow - _lastHeartbeat).TotalSeconds >= _config.Settings.HeartbeatIntervalSeconds)
                {
                    await WriteHeartbeatAsync(ct);
                    _lastHeartbeat = DateTime.UtcNow;
                }
            }
        }
        catch (OperationCanceledException)
        {
            ConsoleLogger.Info("[AnalysisLogger] Остановлен.");
        }
    }

    private async void OnSignal(ArbSignal signal)
    {
        try
        {
            string key = $"{signal.Symbol}_{signal.Exchange}_{signal.Direction}";
            var now = DateTime.UtcNow;
            if (_lastWrite.TryGetValue(key, out var lastTime) && (now - lastTime).TotalSeconds < _config.Settings.DedupSeconds)
                return;
            _lastWrite[key] = now;

            await WriteFullSnapshotAsync(signal, "S", ct: CancellationToken.None);
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[AnalysisLogger ERROR] Ошибка в OnSignal: {ex.Message}");
        }
    }

    private async Task WriteHeartbeatAsync(CancellationToken ct)
    {
        var symbol = _engine.AvailableSymbols.FirstOrDefault();
        if (symbol == null) return;
        await WriteFullSnapshotAsync(null, "H", symbolOverride: symbol, ct: ct);
    }

    private async Task WriteFullSnapshotAsync(ArbSignal? signal, string eventType, string? symbolOverride = null, CancellationToken ct = default)
    {
        string symbol = signal?.Symbol ?? symbolOverride ?? "";
        if (string.IsNullOrEmpty(symbol)) return;

        await _lock.WaitAsync();
        try
        {
            var snapshot = _engine.GetMarketSnapshot(symbol);
            if (snapshot == null || snapshot.Count == 0) return;

            var prices = snapshot.Select(s => s.Price).ToList();
            decimal median = Median(prices);
            decimal stdDev = StdDev(prices, median);

            var zScores = new Dictionary<string, decimal>();
            foreach (var s in snapshot)
            {
                zScores[s.Exchange] = stdDev > 0 ? (s.Price - median) / stdDev : 0;
            }

            decimal bestBid = snapshot.Max(s => s.Bid);
            decimal bestAsk = snapshot.Min(s => s.Ask);
            decimal crossSpread = bestAsk > 0 ? ((bestAsk - bestBid) / bestBid) * 100m : 0;

            var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff};{eventType};{symbol};" +
                       $"{signal?.Exchange ?? "-"};{(signal?.Direction == "OVERPRICED" ? "O" : signal?.Direction == "UNDERPRICED" ? "U" : "-")};" +
                       $"{signal?.ZScore.ToString("F2") ?? "-"};";

            foreach (var ex in _engine.ConfiguredExchanges)
            {
                var book = snapshot.FirstOrDefault(s => s.Exchange == ex);
                if (book != null)
                {
                    decimal spread = book.Ask > 0 ? ((book.Ask - book.Bid) / book.Bid) * 100m : 0;
                    line += $"{book.Price:F4};{spread:F3};{book.BidQty:F1};{book.AskQty:F1};";
                }
                else
                {
                    line += "N/A;N/A;N/A;N/A;";
                }
            }

            line += $"{bestBid:F4};{bestAsk:F4};{crossSpread:F3}";

            await File.AppendAllTextAsync(_csvPath, line + "\r\n", ct);

            if (eventType == "S" && signal != null)
            {
                ConsoleLogger.Debug($"?? [{DateTime.UtcNow:HH:mm:ss}] {symbol} {signal.Exchange} {(signal.ZScore > 0 ? "O" : "U")} Z={signal.ZScore:F2} XS={(crossSpread < -0.25m ? "ARB" : "-")}");
                // Info
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[AnalysisLogger Error] {ex.Message}");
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