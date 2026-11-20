// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: Program.cs
// Version: 1.0.0
// Description: Точка входа приложения. Инициализация и запуск всех модулей бота.
// ============================================================

using CryptoClients.Net;
using CryptoClients.Net.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TradeBot.Core;

class Program
{
    static async Task Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        ConsoleLogger.CurrentLevel = LogLevel.Info;
        ConsoleLogger.Info("=== TradeBot: Z-Score Monitor + Execution + Telegram ===\n");

        // === Загрузка конфигурации ===
        string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
        BotConfig config;

        try
        {
            config = BotConfig.Load(configPath);
            ConsoleLogger.Info($"=== TradeBot v{config.Version} запущен ===\n");
            ConsoleLogger.Success($"[OK] Конфиг загружен: {configPath}");
            ConsoleLogger.Info($"     Бирж: {config.Exchanges.Count}, Монет (core+extended): {config.GetAllSymbols().Count}");
            ConsoleLogger.Info($"     Режим: {config.Mode}, Объём ноги: ${config.Settings.TradeAmount}");
            ConsoleLogger.Info($"     Telegram: {(config.Telegram.Enabled ? "включён" : "выключен")}\n");
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[FATAL] Ошибка загрузки конфига: {ex.Message}");
            ConsoleLogger.Info("Используем настройки по умолчанию.");
            config = new BotConfig();
        }

        string outputDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, config.OutputFolder);
        Directory.CreateDirectory(outputDir);
        ConsoleLogger.Info($"Папка логов: {outputDir}\n");

        string logFilePath = Path.Combine(outputDir, $"bot_log_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        ConsoleLogger.InitFile(logFilePath);

        var services = new ServiceCollection();
        services.AddCryptoClients();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IExchangeOrderBookFactory>();

        // === Уведомления ===
        INotificationService notifier = config.Telegram.Enabled && !string.IsNullOrEmpty(config.Telegram.BotToken)
            ? new TelegramNotificationService(config)
            : (INotificationService)new ConsoleNotificationService();

        // === Модули ===
        var dataEngine = new MarketDataEngine(factory, config);
        IExchangeExecutor executor = new MockExchangeExecutor(dataEngine);

        var executionBot = new ExecutionBot(dataEngine, executor, notifier, config, outputDir);
        var anomalyLogger = new AnomalyLogger(dataEngine, config, outputDir);
        anomalyLogger.OnTradeSignal += executionBot.OnTradeSignal;

        var monitor = new SignalMonitor(dataEngine, outputDir);
        var analysisLogger = new AnalysisLogger(dataEngine, config, outputDir);
        var latencyTester = new LatencyTester(outputDir, config.Settings.LatencyIntervalSeconds);
        var makerSimulator = new MakerSimulator(dataEngine, outputDir);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            ConsoleLogger.Warning("\n[STOP] Остановка...");
        };

        try
        {
            await analysisLogger.InitHeaderAsync(cts.Token);
            await notifier.SendInfoAsync("TradeBot запущен. Фаза 1: подключение WebSocket...");

            ConsoleLogger.Info("ФАЗА 1: Подключение WebSocket...");
            var engineTask = dataEngine.StartAsync(cts.Token);
            await dataEngine.WaitForReadyAsync();

            ConsoleLogger.Info("\nФАЗА 2: Запуск модулей анализа...\n");
            await notifier.SendInfoAsync("WebSocket подключен. Модули анализа запущены.");

            var taskMonitor = monitor.RunAsync(cts.Token);
            var taskAnalysis = analysisLogger.RunAsync(cts.Token);
            var taskLatency = latencyTester.RunAsync(cts.Token);
            var taskExecution = executionBot.RunAsync(cts.Token);
            var taskAnomaly = anomalyLogger.RunAsync(cts.Token);
            //var taskMaker = makerSimulator.RunAsync(cts.Token);

            // Ждём завершения всех задач (работают бесконечно, пока не будет Ctrl+C)
            await Task.WhenAll(engineTask, taskMonitor, taskAnalysis, taskLatency, taskExecution, taskAnomaly /*, taskMaker*/);
        }
        catch (OperationCanceledException)
        {
            await notifier.SendWarningAsync("Бот остановлен пользователем.");
        }
        catch (Exception ex)
        {
            await notifier.SendAlertAsync($"КРИТИЧЕСКАЯ ОШИБКА: {ex.Message}");
            ConsoleLogger.Error($"\n[FATAL] {ex.Message}");
            ConsoleLogger.Error(ex.StackTrace);
        }

        var (connected, failed, reconns, failures, activeSymbols) = dataEngine.GetStats();
        ConsoleLogger.Info($"\n=== ИТОГИ СЕССИИ ===");
        ConsoleLogger.Info($"WebSocket активно: {connected}, упало: {failed}");
        ConsoleLogger.Info($"Переподключений: {reconns}, отказов: {failures}");
        ConsoleLogger.Info($"Рабочих монет: {activeSymbols}");
        ConsoleLogger.Info($"\nФайлы в: {outputDir}");
        ConsoleLogger.Info($"Полный лог консоли: {logFilePath}");
        

        ConsoleLogger.Close();
    }
}