// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: ConsoleLogger.cs
// Version: 1.0.0
// Description: Система логирования с фильтрацией по уровням и записью в файл.
// ============================================================

using System;
using System.IO;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Success = 2,
    Warning = 3,
    Error = 4
}

public static class ConsoleLogger
{
    // Жестко задаем уровень Info по умолчанию
    public static LogLevel CurrentLevel = LogLevel.Info;

    private static readonly object _consoleLock = new object();
    private static StreamWriter _fileWriter;

    public static void InitFile(string path)
    {
        try
        {
            _fileWriter = new StreamWriter(path, append: false) { AutoFlush = true };
            // Явно пишем текущий уровень в лог при инициализации для проверки
            WriteLine($"[ConsoleLogger] Инициализирован. Текущий уровень логирования: {CurrentLevel}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ConsoleLogger] Не удалось открыть лог-файл: {ex.Message}");
        }
    }

    public static void Debug(string message) => WriteColored(message, ConsoleColor.Gray, LogLevel.Debug);
    public static void Info(string message) => WriteColored(message, ConsoleColor.Blue, LogLevel.Info);
    public static void Success(string message) => WriteColored(message, ConsoleColor.Green, LogLevel.Success);
    public static void Warning(string message) => WriteColored(message, ConsoleColor.Yellow, LogLevel.Warning);
    public static void Error(string message) => WriteColored(message, ConsoleColor.Red, LogLevel.Error);

    public static void Write(string message)
    {
        lock (_consoleLock)
        {
            Console.Write(message);
            _fileWriter?.Write(message);
        }
    }

    public static void WriteLine(string message)
    {
        lock (_consoleLock)
        {
            Console.WriteLine(message);
            _fileWriter?.WriteLine(message);
        }
    }

    public static void WriteColored(string message, ConsoleColor color, LogLevel level)
    {
        // Жесткая фильтрация: если уровень сообщения ниже текущего, игнорируем полностью
        if ((int)level < (int)CurrentLevel)
        {
            return;
        }

        lock (_consoleLock)
        {
            var old = Console.ForegroundColor;
            Console.ForegroundColor = color;
            Console.WriteLine(message);
            Console.ForegroundColor = old;
            _fileWriter?.WriteLine(message);
            _fileWriter?.Flush(); // Гарантируем немедленную запись в файл
        }
    }

    public static void Close()
    {
        lock (_consoleLock)
        {
            _fileWriter?.Flush();
            _fileWriter?.Dispose();
            _fileWriter = null;
        }
    }
}