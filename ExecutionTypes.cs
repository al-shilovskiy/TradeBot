// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: ExecutionTypes.cs
// Version: 1.0.0
// Description: 
// ============================================================

using System;

// Типы ордеров
public enum OrderSide { Buy, Sell }
public enum OrderType { Maker, Taker }
public enum OrderStatus { Open, Filled, Cancelled, Rejected }

// Дескриптор ордера
public class OrderHandle
{
    public string Id = "";
    public string Exchange = "";
    public string Symbol = "";
    public OrderSide Side;
    public OrderType Type;
    public decimal Price;
    public decimal Qty;
    public decimal FilledQty;
    public OrderStatus Status;
    public DateTime CreatedUtc;
}

// Торговый сигнал от AnomalyLogger
public class TradeSignal
{
    public string Type = "";
    public string Symbol = "";
    public string BuyExchange = "";
    public string SellExchange = "";
    public decimal BuyPrice;
    public decimal SellPrice;
    public decimal EdgePct;
    public DateTime Timestamp;
}

// Интерфейс исполнителя ордеров (Mock или Real)
public interface IExchangeExecutor
{
    System.Threading.Tasks.Task<OrderHandle> PlaceLimitOrder(string exchange, string symbol, OrderSide side, decimal price, decimal qty);
    System.Threading.Tasks.Task<OrderHandle> PlaceMarketOrder(string exchange, string symbol, OrderSide side, decimal qty);
    System.Threading.Tasks.Task CancelOrder(string exchange, string orderId);
    OrderStatus GetOrderStatus(string exchange, string orderId);
    decimal GetFeePct(string exchange, OrderType type, OrderSide side);
}