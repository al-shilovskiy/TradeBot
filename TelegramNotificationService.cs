// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: TelegramNotificationService.cs
// Version: 1.0.0
// Description: 
// ============================================================

using System;
using System.Threading.Tasks;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using TradeBot.Core;

public class TelegramNotificationService : INotificationService
{
    private readonly ITelegramBotClient? _botClient;
    private readonly ChatId? _chatId;
    private readonly bool _isEnabled;

    public TelegramNotificationService(BotConfig config)
    {
        _isEnabled = config.Telegram.Enabled && !string.IsNullOrWhiteSpace(config.Telegram.BotToken);

        if (_isEnabled)
        {
            _botClient = new TelegramBotClient(config.Telegram.BotToken);

            // В версии 22.x ChatId создаётся из строки или long
            if (long.TryParse(config.Telegram.ChatId, out var chatIdLong))
                _chatId = new ChatId(chatIdLong);
            else
                _chatId = new ChatId(config.Telegram.ChatId);
        }
    }

    public async Task SendInfoAsync(string message)
    {
        if (!_isEnabled) return;
        await SendMessageAsync($"[INFO]\n{message}");
    }

    public async Task SendWarningAsync(string message)
    {
        if (!_isEnabled) return;
        await SendMessageAsync($"[WARNING]\n{message}");
    }

    public async Task SendAlertAsync(string message)
    {
        if (!_isEnabled) return;
        await SendMessageAsync($"[ALERT]\n{message}");
    }

    private async Task SendMessageAsync(string text)
    {
        if (_botClient == null || _chatId == null) return;
        try
        {
            string fullMessage = $"`{DateTime.Now:HH:mm:ss}`\n{text}";
            await _botClient.SendMessage(
                chatId: _chatId,
                text: fullMessage,
                parseMode: Telegram.Bot.Types.Enums.ParseMode.Markdown
            );
        }
        catch (ApiRequestException e)
        {
            Console.WriteLine($"[Telegram Error] {e.Message}");
        }
        catch (Exception e)
        {
            Console.WriteLine($"[Telegram Error] {e.Message}");
        }
    }
}