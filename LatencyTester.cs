// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: LatencyTester.cs
// Version: 1.0.0
// Description: Модуль тестирования задержек REST API бирж.
// ============================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

public class LatencyTester
{
    private readonly HttpClient _httpClient;
    private readonly string _csvPath;
    private readonly int _intervalSeconds;

    private readonly Dictionary<string, string> _endpoints = new()
    {
        ["Bybit"] = "https://api.bybit.com/v5/market/tickers?category=spot&symbol=BTCUSDT",
        ["Mexc"] = "https://api.mexc.com/api/v3/ticker/price?symbol=BTCUSDT",
        ["Bitget"] = "https://api.bitget.com/api/v2/spot/market/tickers?symbol=BTCUSDT",
        ["BingX"] = "https://open-api.bingx.com/openApi/swap/v2/quote/ticker?symbol=BTC-USDT"        
    };


    //  ["OKX"] = "https://www.okx.com/api/v5/market/ticker?instId=BTC-USDT",
    //  ["GateIo"] = "https://api.gateio.ws/api/v4/spot/tickers?currency_pair=BTC_USDT"

    public LatencyTester(string outputDir, int intervalSeconds = 60)
    {
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _intervalSeconds = intervalSeconds;
        Directory.CreateDirectory(outputDir);
        _csvPath = Path.Combine(outputDir, $"latency_log_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await File.WriteAllTextAsync(_csvPath, "Timestamp;Exchange;Endpoint;ResponseTime_ms;Success;StatusCode\r\n", ct);
        ConsoleLogger.Info($"[LatencyTester] Запуск. Файл: {_csvPath}");
        ConsoleLogger.Info($"[LatencyTester] Замеры каждые {_intervalSeconds} секунд.\n");

        try
        {
            while (!ct.IsCancellationRequested)
            {
                foreach (var kvp in _endpoints)
                {
                    if (ct.IsCancellationRequested) break;

                    string exchange = kvp.Key;
                    string url = kvp.Value;

                    var stopwatch = Stopwatch.StartNew();
                    try
                    {
                        var response = await _httpClient.GetAsync(url, ct);
                        stopwatch.Stop();

                        bool success = response.IsSuccessStatusCode;
                        int statusCode = (int)response.StatusCode;

                        var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff};{exchange};{url};{stopwatch.ElapsedMilliseconds};{success};{statusCode}";
                        await File.AppendAllTextAsync(_csvPath, line + "\r\n", ct);

                        if (stopwatch.ElapsedMilliseconds > 500)
                        {
                            ConsoleLogger.Warning($"? {exchange}: {stopwatch.ElapsedMilliseconds} мс (статус: {statusCode})");
                        }
                    }
                    catch (Exception ex)
                    {
                        stopwatch.Stop();
                        var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff};{exchange};{url};{stopwatch.ElapsedMilliseconds};False;Exception:{ex.Message.Substring(0, Math.Min(50, ex.Message.Length))}";
                        await File.AppendAllTextAsync(_csvPath, line + "\r\n", ct);
                        ConsoleLogger.Error($"x {exchange}: Ошибка - {ex.Message.Substring(0, Math.Min(50, ex.Message.Length))}");
                    }

                    await Task.Delay(200, ct);
                }

                ConsoleLogger.Info($"[{DateTime.UtcNow:HH:mm:ss}] ======================== Замер завершен. Следующий через {_intervalSeconds} сек... ========================");
                await Task.Delay(_intervalSeconds * 1000, ct);
            }
        }
        catch (OperationCanceledException)
        {
            ConsoleLogger.Info("[LatencyTester] Остановлен.");
        }
    }
}