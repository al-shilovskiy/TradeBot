// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: MockExchangeExecutor.cs
// Version: 1.2.0
// Description: Симулятор биржи для paper-trading режима.
// ============================================================

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CryptoExchange.Net.Objects;

public class MockExchangeExecutor : IExchangeExecutor
{
    private readonly MarketDataEngine _engine;
    private readonly BotConfig _config;
    private readonly Dictionary<string, OrderHandle> _orders = new();
    private int _counter;

    private static readonly Dictionary<(string ex, OrderType t), decimal> Fees = new()
    {
        [("Mexc", OrderType.Taker)] = 0.0005m,
        [("BingX", OrderType.Taker)] = 0.0010m,
        [("Bybit", OrderType.Taker)] = 0.0010m,
        [("OKX", OrderType.Taker)] = 0.0010m,
        [("Bitget", OrderType.Taker)] = 0.0010m,
        [("GateIo", OrderType.Taker)] = 0.0010m,
        [("HTX", OrderType.Taker)] = 0.0010m,
        [("KuCoin", OrderType.Taker)] = 0.0010m
    };

    public MockExchangeExecutor(MarketDataEngine engine, BotConfig config)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public Task<OrderHandle> PlaceLimitOrder(string exchange, string symbol, OrderSide side, decimal price, decimal qty)
    {
        var id = $"mock-{exchange}-{++_counter}";
        var handle = new OrderHandle
        {
            Id = id,
            Exchange = exchange,
            Symbol = symbol,
            Side = side,
            Type = OrderType.Maker,
            Price = price,
            Qty = qty,
            Status = OrderStatus.Open,
            CreatedUtc = DateTime.UtcNow
        };

        // Проверяем немедленное исполнение
        var key = $"{exchange}_{symbol}";
        ConsoleLogger.Debug($"[MockExec] PlaceLimitOrder: {id} {side} {symbol} на {exchange} по {price:F4} qty={qty:F2}");

        if (_engine.Books.TryGetValue(key, out var book) && book.Status == OrderBookStatus.Synced)
        {
            var bid = book.BestBid?.Price ?? 0m;
            var ask = book.BestAsk?.Price ?? 0m;
            ConsoleLogger.Debug($"[MockExec] Книга {key}: bid={bid:F4}, ask={ask:F4}, status={book.Status}");

            if (side == OrderSide.Buy && ask > 0 && ask <= price)
            {
                handle.Status = OrderStatus.Filled;
                handle.FilledQty = qty;
                ConsoleLogger.Debug($"[MockExec] ✅ Ордер {id} исполнен немедленно (ask={ask:F4} <= price={price:F4})");
            }
            else if (side == OrderSide.Sell && bid > 0 && bid >= price)
            {
                handle.Status = OrderStatus.Filled;
                handle.FilledQty = qty;
                ConsoleLogger.Debug($"[MockExec] ✅ Ордер {id} исполнен немедленно (bid={bid:F4} >= price={price:F4})");
            }
            else
            {
                ConsoleLogger.Debug($"[MockExec] Ордер {id} не исполнен: side={side}, bid={bid:F4}, ask={ask:F4}, price={price:F4}");
            }
        }
        else
        {
            ConsoleLogger.Warning($"[MockExec] ⚠️ Книга {key} не найдена или не Synced");
        }

        _orders[id] = handle;
        return Task.FromResult(handle);
    }

    public Task<OrderHandle> PlaceMarketOrder(string exchange, string symbol, OrderSide side, decimal qty)
    {
        var id = $"mock-{exchange}-{++_counter}";
        var handle = new OrderHandle
        {
            Id = id,
            Exchange = exchange,
            Symbol = symbol,
            Side = side,
            Type = OrderType.Taker,
            Price = 0m,
            Qty = qty,
            Status = OrderStatus.Filled,
            FilledQty = qty,
            CreatedUtc = DateTime.UtcNow
        };
        _orders[id] = handle;
        ConsoleLogger.Debug($"[MockExec] Рыночный ордер {id} ({side} {symbol} на {exchange}) исполнен");
        return Task.FromResult(handle);
    }

    public Task CancelOrder(string exchange, string orderId)
    {
        if (_orders.TryGetValue(orderId, out var o) && o.Status == OrderStatus.Open)
            o.Status = OrderStatus.Cancelled;
        return Task.CompletedTask;
    }

    public OrderStatus GetOrderStatus(string exchange, string orderId)
    {
        if (!_orders.TryGetValue(orderId, out var o)) return OrderStatus.Rejected;
        if (o.Status != OrderStatus.Open) return o.Status;

        var key = $"{exchange}_{o.Symbol}";
        if (_engine.Books.TryGetValue(key, out var book) && book.Status == OrderBookStatus.Synced)
        {
            var bid = book.BestBid?.Price ?? 0m;
            var ask = book.BestAsk?.Price ?? 0m;

            ConsoleLogger.Debug($"[MockExec] Проверка {orderId}: {o.Side} {o.Symbol} на {exchange}, цена={o.Price:F4}, bid={bid:F4}, ask={ask:F4}");

            if (o.Side == OrderSide.Buy && ask > 0 && ask <= o.Price)
            {
                
                ConsoleLogger.Debug($"[MockExec] ✅ Ордер {orderId} исполнен (покупка: ask={ask:F4} <= price={o.Price:F4})");
                o.Status = OrderStatus.Filled;
                o.FilledQty = o.Qty;
            }
            else if (o.Side == OrderSide.Sell && bid > 0 && bid >= o.Price)
            {
                ConsoleLogger.Debug($"[MockExec] ✅ Ордер {orderId} исполнен (продажа: bid={bid:F4} >= price={o.Price:F4})");
                o.Status = OrderStatus.Filled;
                o.FilledQty = o.Qty;
            }
        }
        else
        {
            ConsoleLogger.Warning($"[MockExec] ⚠️ Книга {key} не Synced или не найдена");
        }
        return o.Status;
    }

    public decimal GetFeePct(string exchange, OrderType type, OrderSide side)
    {
        bool isMaker = type == OrderType.Maker;
        return _config.GetFeePct(exchange, isMaker);
    }
}