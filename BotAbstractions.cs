// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: BotAbstractions.cs
// Version: 1.0.0
// Description: 
// ============================================================

using System;
using System.Threading.Tasks;

namespace TradeBot.Core
{
    public interface IBotController
    {
        Task StartTradingAsync();
        Task StopTradingAsync();
        Task PauseTradingAsync();
        Task ResumeTradingAsync();
        Task<BotStatus> GetStatusAsync();
        Task<BotStatistics> GetStatisticsAsync();
    }

    public interface INotificationService
    {
        Task SendInfoAsync(string message);
        Task SendWarningAsync(string message);
        Task SendAlertAsync(string message);
    }

    public interface IConfigurationStore
    {
        Task<BotConfig> LoadConfigAsync();
        Task SaveConfigAsync(BotConfig config);
    }

    public class BotStatus
    {
        public bool IsRunning { get; set; }
        public bool IsPaused { get; set; }
        public int ActiveConnections { get; set; }
        public DateTime LastHeartbeat { get; set; }
    }

    public class BotStatistics
    {
        public int TotalSignals { get; set; }
        public int FilledTrades { get; set; }
        public int UnwoundTrades { get; set; }
        public decimal TotalPnL { get; set; }
    }
}