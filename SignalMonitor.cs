// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: SignalMonitor.cs
// Version: 1.0.0
// Description: 
// ============================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

public class SignalMonitor
{
    private readonly MarketDataEngine _engine;
    private readonly string _csvPath;
    private readonly Dictionary<string, DateTime> _lastWrite = new();
    private int _signalCount;
    private const int DedupSeconds = 60;

    public SignalMonitor(MarketDataEngine engine, string outputDir)
    {
        _engine = engine;
        Directory.CreateDirectory(outputDir);
        _csvPath = Path.Combine(outputDir, $"signals_summary_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
        _engine.OnArbSignal += OnSignal;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await File.WriteAllTextAsync(_csvPath, "Timestamp;Symbol;Ex;Dir;Z\r\n", ct);
        try { while (!ct.IsCancellationRequested) await Task.Delay(5000, ct); }
        catch (OperationCanceledException) { ConsoleLogger.Info($"[SignalMonitor] Сигналов (после дедупликации): {_signalCount}"); }
    }

    private static string ExCode(string ex) => ex switch
    {
        "Mexc" => "MX",
        "BingX" => "BX",
        "Bybit" => "BY",
        "Bitget" => "BG",
        "OKX" => "OK",
        _ => ex
    };

    private async void OnSignal(ArbSignal signal)
    {
        try
        {
            string key = $"{signal.Symbol}_{signal.Exchange}_{signal.Direction}";
            var now = DateTime.UtcNow;
            if (_lastWrite.TryGetValue(key, out var last) && (now - last).TotalSeconds < DedupSeconds)
                return;
            _lastWrite[key] = now;
            _signalCount++;
            string dir = signal.Direction == "OVERPRICED" ? "O" : "U";
            var line = $"{now:HH:mm:ss};{signal.Symbol};{ExCode(signal.Exchange)};{dir};{signal.ZScore:F2}";
            try { await File.AppendAllTextAsync(_csvPath, line + "\r\n"); } catch { }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[SignalMonitor ERROR] Ошибка в OnSignal: {ex.Message}");
        }
    }
}