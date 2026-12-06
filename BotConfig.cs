// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: BotConfig.cs
// Version: 1.2.7
// Description: Классы конфигурации бота. Поддержка индивидуальных пулов монет для бирж.
// ============================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

public class BotConfig
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "paper";

    [JsonPropertyName("exchanges")]
    public Dictionary<string, ExchangeConfig> Exchanges { get; set; } = new();

    [JsonPropertyName("outputFolder")]
    public string OutputFolder { get; set; } = "monitor_output";

    [JsonPropertyName("settings")]
    public TradingSettings Settings { get; set; } = new();

    [JsonPropertyName("connectionDelays")]
    public Dictionary<string, int> ConnectionDelays { get; set; } = new();

    [JsonPropertyName("telegram")]
    public TelegramConfig Telegram { get; set; } = new();

    [JsonPropertyName("apiKeys")]
    public Dictionary<string, ApiKeyConfig> ApiKeys { get; set; } = new();

    [JsonPropertyName("rebalance")]
    public RebalanceConfig Rebalance { get; set; } = new();

    [JsonPropertyName("virtualBalances")]
    public VirtualBalanceConfig VirtualBalances { get; set; } = new();

    /// <summary>
    /// Комиссии бирж. Ключ — название биржи (Bybit, BingX, Mexc, Bitget).
    /// </summary>
    [JsonPropertyName("exchangeFees")]
    public Dictionary<string, ExchangeFeeConfig> ExchangeFees { get; set; } = new()
    {
        // Дефолтные значения, если в конфиге не указаны
        ["Bybit"] = new ExchangeFeeConfig { Maker = 0.001m, Taker = 0.001m },
        ["BingX"] = new ExchangeFeeConfig { Maker = 0.001m, Taker = 0.001m },
        ["Mexc"] = new ExchangeFeeConfig { Maker = 0.000m, Taker = 0.0005m },
        ["Bitget"] = new ExchangeFeeConfig { Maker = 0.001m, Taker = 0.001m }
    };

    /// <summary>
    /// Получить комиссию для конкретной биржи и типа ордера.
    /// </summary>
    public decimal GetFeePct(string exchange, bool isMaker)
    {
        if (ExchangeFees != null && ExchangeFees.TryGetValue(exchange, out var feeConfig))
        {
            return isMaker ? feeConfig.Maker : feeConfig.Taker;
        }
        // Дефолт — 0.1% maker, 0.2% taker
        return isMaker ? 0.001m : 0.002m;
    }

    [JsonPropertyName("tradingEnabled")]
    public Dictionary<string, bool> TradingEnabled { get; set; } = new()
    {
        ["Mexc"] = false,
        ["BingX"] = true,
        ["Bybit"] = true,
        ["Bitget"] = false,
        ["GateIo"] = false
    };

    // Получить список бирж (имена)
    public List<string> GetExchangeNames() => Exchanges.Keys.ToList();

    // Получить монеты для конкретной биржи
    public List<string> GetSymbolsForExchange(string exchange)
    {
        if (Exchanges.TryGetValue(exchange, out var config))
            return config.Symbols;
        return new List<string>();
    }

    // Получить все уникальные монеты со всех бирж
    public List<string> GetAllSymbols()
    {
        var allSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var exchange in Exchanges.Values)
        {
            foreach (var symbol in exchange.Symbols)
                allSymbols.Add(symbol.ToUpperInvariant());
        }
        return allSymbols.ToList();
    }

    public static BotConfig Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Config not found: {path}");
        var json = File.ReadAllText(path);
        var config = JsonSerializer.Deserialize<BotConfig>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        return config ?? new BotConfig();
    }
}

public class ExchangeConfig
{
    [JsonPropertyName("symbols")]
    public List<string> Symbols { get; set; } = new();
}

public class TradingSettings
{
    [JsonPropertyName("tradeAmount")]
    public decimal TradeAmount { get; set; } = 100m;

    [JsonPropertyName("minEdgePct")]
    public decimal MinEdgePct { get; set; } = 0.25m;

    [JsonPropertyName("fillTimeoutSeconds")]
    public int FillTimeoutSeconds { get; set; } = 30;

    [JsonPropertyName("maxConcurrentPositions")]
    public int MaxConcurrentPositions { get; set; } = 10;

    [JsonPropertyName("zScoreThreshold")]
    public decimal ZScoreThreshold { get; set; } = 2.0m;

    [JsonPropertyName("minDeviationPct")]
    public decimal MinDeviationPct { get; set; } = 0.15m;

    [JsonPropertyName("xSpreadThreshold")]
    public decimal XSpreadThreshold { get; set; } = -0.25m;

    [JsonPropertyName("emaAlpha")]
    public decimal EmaAlpha { get; set; } = 0.1m;

    [JsonPropertyName("dedupSeconds")]
    public int DedupSeconds { get; set; } = 60;

    [JsonPropertyName("heartbeatIntervalSeconds")]
    public int HeartbeatIntervalSeconds { get; set; } = 300;

    [JsonPropertyName("healthCheckIntervalSeconds")]
    public int HealthCheckIntervalSeconds { get; set; } = 30;

    [JsonPropertyName("staleThresholdSeconds")]
    public int StaleThresholdSeconds { get; set; } = 300;

    [JsonPropertyName("latencyIntervalSeconds")]
    public int LatencyIntervalSeconds { get; set; } = 60;

    [JsonPropertyName("minExchangesPerSymbol")]
    public int MinExchangesPerSymbol { get; set; } = 3;
}

public class TelegramConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = false;

    [JsonPropertyName("botToken")]
    public string BotToken { get; set; } = "";

    [JsonPropertyName("chatId")]
    public string ChatId { get; set; } = "";
}

public class ApiKeyConfig
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = "";

    [JsonPropertyName("secret")]
    public string Secret { get; set; } = "";
}

public class RebalanceConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("checkIntervalMinutes")]
    public int CheckIntervalMinutes { get; set; } = 10;

    [JsonPropertyName("disbalanceThresholdPct")]
    public decimal DisbalanceThresholdPct { get; set; } = 30;

    [JsonPropertyName("criticalThresholdPct")]
    public decimal CriticalThresholdPct { get; set; } = 50;

    [JsonPropertyName("minUsdtBalance")]
    public decimal MinUsdtBalance { get; set; } = 100;

    [JsonPropertyName("maxUsdtBalance")]
    public decimal MaxUsdtBalance { get; set; } = 300;

    [JsonPropertyName("minBalancePerCoinUsd")]
    public decimal MinBalancePerCoinUsd { get; set; } = 50;

    [JsonPropertyName("targetUsdtAllocationPct")]
    public decimal TargetUsdtAllocationPct { get; set; } = 40;

    [JsonPropertyName("targetCoinsAllocationPct")]
    public decimal TargetCoinsAllocationPct { get; set; } = 60;

    [JsonPropertyName("pauseTradingDuringRebalance")]
    public bool PauseTradingDuringRebalance { get; set; } = true;

    [JsonPropertyName("maxRebalanceTradesPerCycle")]
    public int MaxRebalanceTradesPerCycle { get; set; } = 5;

    [JsonPropertyName("cooldownAfterRebalanceMinutes")]
    public int CooldownAfterRebalanceMinutes { get; set; } = 10;

    [JsonPropertyName("interExchangeTransferEnabled")]
    public bool InterExchangeTransferEnabled { get; set; } = false;

    [JsonPropertyName("coinsToHold")]
    public List<string> CoinsToHold { get; set; } = new()
    {
        "BTC", "ETH", "SOL", "ADA", "DOT", "AVAX", "LINK", "UNI", "AAVE", "NEAR",
        "FLOKI", "PEPE", "POL", "WIF"
    };

    [JsonPropertyName("logBalancesToFile")]
    public bool LogBalancesToFile { get; set; } = false;

    /// <summary>
    /// Минимальная прибыль в процентах, при которой имеет смысл исполнять отложенный ордер на ребаланс.
    /// Учитывает комиссии биржи и гарантирует, что ребаланс не убыточен.
    /// </summary>
    [JsonPropertyName("minProfitForRebalancePct")]
    public decimal MinProfitForRebalancePct { get; set; } = 0.1m;

    /// <summary>
    /// Таймаут отложенного ордера на ребаланс (в минутах).
    /// Если за это время цена не достигла целевого уровня, ордер отменяется.
    /// </summary>
    [JsonPropertyName("pendingOrderTimeoutMinutes")]
    public int PendingOrderTimeoutMinutes { get; set; } = 5;

    /// <summary>
    /// Включить отложенную балансировку через лимитные ордера.
    /// Если false — отложенные ордера не создаются и не исполняются.
    /// </summary>
    [JsonPropertyName("enablePendingRebalance")]
    public bool EnablePendingRebalance { get; set; } = false;
}

public class VirtualBalanceConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = false;

    [JsonPropertyName("exchanges")]
    public Dictionary<string, Dictionary<string, decimal>> Exchanges { get; set; } = new();
}

/// <summary>
/// Конфигурация комиссий для конкретной биржи.
/// Значения в долях (0.001 = 0.1%, 0.002 = 0.2%).
/// </summary>
public class ExchangeFeeConfig
{
    /// <summary>
    /// Комиссия maker (для лимитных ордеров, которые попадают в стакан).
    /// </summary>
    [JsonPropertyName("maker")]
    public decimal Maker { get; set; } = 0.001m;

    /// <summary>
    /// Комиссия taker (для рыночных ордеров, которые сразу исполняются).
    /// </summary>
    [JsonPropertyName("taker")]
    public decimal Taker { get; set; } = 0.002m;
}