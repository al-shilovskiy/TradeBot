// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: MakerSimulator.cs
// Version: 1.0.0
// Description: 
// ============================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CryptoExchange.Net.Objects;

public class MakerSimulator
{
    private readonly MarketDataEngine _engine;
    private readonly string _csvPath;
    private readonly Dictionary<string, VirtualOrder> _activeOrders = new();
    private readonly Dictionary<string, DateTime> _cooldowns = new();
    private static readonly SemaphoreSlim _fileLock = new SemaphoreSlim(1, 1);

    public const decimal TradeAmount = 100m;
    public const int TimeoutMinutes = 5;
    private const int CooldownMinutes = 5;

    public MakerSimulator(MarketDataEngine engine, string outputDir)
    {
        _engine = engine;
        Directory.CreateDirectory(outputDir);
        _csvPath = Path.Combine(outputDir, $"maker_simulation_{DateTime.Now:yyyyMMdd_HHmmss}.csv");

        _engine.OnArbSignal += OnSignal;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await File.WriteAllTextAsync(_csvPath, "Timestamp;Symbol;Leg1_Exchange;Leg1_Type;Leg1_Price;Leg2_Exchange;Leg2_Type;Leg2_Price;Result;Profit_USD;Profit_Pct\r\n", ct);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct);
                CheckActiveOrders();
            }
        }
        catch (OperationCanceledException)
        {
            ConsoleLogger.Info("[MakerSimulator] Остановка симулятора.");
        }
    }

    private void OnSignal(ArbSignal signal)
    {
        try
        {
            string signalKey = $"{signal.Symbol}_{signal.Exchange}_{signal.Direction}";

            if (_cooldowns.TryGetValue(signalKey, out var cooldownTime) &&
                (DateTime.UtcNow - cooldownTime).TotalMinutes < CooldownMinutes)
                return;

            if (_activeOrders.ContainsKey(signalKey)) return;
            if (signal.Book == null) return;

            bool isBuy = signal.Direction == "UNDERPRICED";
            decimal targetPrice = isBuy ? signal.Book.BestBid.Price * 1.00001m : signal.Book.BestAsk.Price * 0.99999m;

            _activeOrders[signalKey] = new VirtualOrder
            {
                Symbol = signal.Symbol,
                Leg1Exchange = signal.Exchange,
                Leg1Type = isBuy ? "BUY_MAKER" : "SELL_MAKER",
                TargetPrice = targetPrice,
                StartTime = DateTime.UtcNow,
                IsLeg1Filled = false,
                Leg2Exchange = isBuy ? "BingX" : "Mexc",
                Leg2Type = isBuy ? "SELL_MAKER" : "BUY_MAKER"
            };
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[MakerSimulator ERROR] Ошибка в OnSignal: {ex.Message}");
        }
    }

    private async Task CheckActiveOrders()
    {
        var toRemove = new List<string>();
        foreach (var kvp in _activeOrders.ToList())
        {
            var order = kvp.Value;
            var elapsed = (DateTime.UtcNow - order.StartTime).TotalMinutes;

            if (elapsed > TimeoutMinutes)
            {
                await LogResult(order, "TIMEOUT", 0, 0);
                toRemove.Add(kvp.Key);
                continue;
            }

            var bookKey = $"{order.Leg1Exchange}_{order.Symbol}";
            if (_engine.Books.TryGetValue(bookKey, out var book) && book.Status == OrderBookStatus.Synced)
            {
                if (!order.IsLeg1Filled)
                {
                    if (order.Leg1Type == "BUY_MAKER" && book.BestBid.Price >= order.TargetPrice) order.IsLeg1Filled = true;
                    if (order.Leg1Type == "SELL_MAKER" && book.BestAsk.Price <= order.TargetPrice) order.IsLeg1Filled = true;
                }

                if (order.IsLeg1Filled && !order.IsLeg2Filled)
                {
                    order.IsLeg2Filled = true;

                    decimal fee1 = order.Leg1Exchange == "Mexc" ? 0m : TradeAmount * 0.0002m;
                    decimal fee2 = order.Leg2Exchange == "Mexc" ? 0m : TradeAmount * 0.0002m;

                    decimal grossProfit = TradeAmount * 0.0015m;
                    decimal netProfit = grossProfit - fee1 - fee2;
                    decimal pct = (netProfit / TradeAmount) * 100m;

                    await LogResult(order, "FILLED", netProfit, pct);
                    toRemove.Add(kvp.Key);

                    _cooldowns[kvp.Key] = DateTime.UtcNow;
                }
            }
        }

        foreach (var key in toRemove) _activeOrders.Remove(key);
    }

    private async Task LogResult(VirtualOrder order, string result, decimal profitUsd, decimal profitPct)
    {
        var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss};{order.Symbol};{order.Leg1Exchange};{order.Leg1Type};{order.TargetPrice:F6};{order.Leg2Exchange};{order.Leg2Type};N/A;{result};{profitUsd:+0.00;-0.00};{profitPct:+0.000;-0.000}";

        await _fileLock.WaitAsync();
        try
        {
            await File.AppendAllTextAsync(_csvPath, line + "\r\n");
        }
        finally
        {
            _fileLock.Release();
        }

        if (result == "FILLED")
            ConsoleLogger.Success($"+ SIM: {order.Symbol} на {order.Leg1Exchange} исполнен! PnL: {profitUsd:+0.00}$ ({profitPct:+0.000}%)");
    }
}

public class VirtualOrder
{
    public string Symbol = "";
    public string Leg1Exchange = "";
    public string Leg1Type = "";
    public string Leg2Exchange = "";
    public string Leg2Type = "";
    public decimal TargetPrice;
    public DateTime StartTime;
    public bool IsLeg1Filled, IsLeg2Filled;
}