// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: ConsoleNotificationService.cs
// Version: 1.0.0
// Description: 
// ============================================================

using System;
using System.Threading.Tasks;
using TradeBot.Core;

public class ConsoleNotificationService : INotificationService
{
    public Task SendInfoAsync(string message)
    {
        Console.WriteLine($"[INFO] {message}");
        return Task.CompletedTask;
    }

    public Task SendWarningAsync(string message)
    {
        Console.WriteLine($"[WARN] {message}");
        return Task.CompletedTask;
    }

    public Task SendAlertAsync(string message)
    {
        Console.WriteLine($"[ALERT] {message}");
        return Task.CompletedTask;
    }
}