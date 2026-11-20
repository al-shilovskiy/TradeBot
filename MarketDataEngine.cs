// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: MarketDataEngine.cs
// Version: 1.0.0
// Description: Движок подключения к биржам и анализа рынка. Поддерживает индивидуальные пулы монет.
// ============================================================

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CryptoClients.Net.Interfaces;
using CryptoExchange.Net.Interfaces;
using CryptoExchange.Net.Objects;
using CryptoExchange.Net.SharedApis;
using TradeBot.Core;

public class MarketDataEngine
{
    public readonly List<string> ConfiguredExchanges;
    public readonly List<string> ConfiguredSymbols;
    private readonly BotConfig _config;

    // Словарь: биржа -> список монет для неё
    private readonly Dictionary<string, List<string>> _exchangeSymbols;

    private readonly IExchangeOrderBookFactory _factory;
    public ConcurrentDictionary<string, ISymbolOrderBook> Books { get; } = new();
    private readonly ConcurrentDictionary<string, ConnectionState> _connections = new();
    private readonly ConcurrentDictionary<string, int> _retryCounts = new();

    private readonly Dictionary<string, int> _connectionDelays;

    private readonly Dictionary<string, List<string>> _availabilityMatrix = new();
    private readonly object _matrixLock = new object();
    public List<string> AvailableSymbols { get; private set; } = new();

    public event Action<ArbSignal>? OnArbSignal;
    public bool IsReady { get; private set; } = false;
    public event Action? OnReady;
    private readonly TaskCompletionSource<bool> _readyTcs = new TaskCompletionSource<bool>();
    public Task WaitForReadyAsync() => _readyTcs.Task;

    private int _totalReconnections = 0;
    private int _totalFailures = 0;

    public MarketDataEngine(IExchangeOrderBookFactory factory, BotConfig config)
    {
        _factory = factory;
        _config = config;
        ConfiguredExchanges = config.GetExchangeNames();
        ConfiguredSymbols = config.GetAllSymbols();

        // Создаём словарь: биржа -> её монеты
        _exchangeSymbols = new Dictionary<string, List<string>>();
        foreach (var exchange in ConfiguredExchanges)
        {
            _exchangeSymbols[exchange] = config.GetSymbolsForExchange(exchange);
        }

        _connectionDelays = config.ConnectionDelays ?? new Dictionary<string, int>
        {
            ["Mexc"] = 50,
            ["BingX"] = 50,
            ["Bybit"] = 50,
            ["Bitget"] = 500,
            ["GateIo"] = 1000,
            ["HTX"] = 500,
            ["KuCoin"] = 500
        };
    }

    public async Task StartAsync(CancellationToken ct)
    {
        ConsoleLogger.Info($"=== ФАЗА 1: Быстрое подключение ({ConfiguredExchanges.Count} бирж x {ConfiguredSymbols.Count} монет) ===\n");

        // Выводим информацию о монетах для каждой биржи
        foreach (var exchange in ConfiguredExchanges)
        {
            var symbols = _exchangeSymbols[exchange];
            ConsoleLogger.Info($"  {exchange}: {symbols.Count} монет");
        }
        ConsoleLogger.Info("");

        // Параллельное подключение — только 1 проход, без переподключений
        var connectionTasks = ConfiguredExchanges.Select(async exchange =>
        {
            await ConnectExchangeAsync(exchange, ct, isFirstPass: true);
        });

        await Task.WhenAll(connectionTasks);

        BuildAvailabilityMatrix();

        var connectedCount = _connections.Count(c => c.Value.Status == ConnectionStatus.Connected);
        ConsoleLogger.Success($"\n[OK] WebSocket-подключений: {connectedCount}");

        ConsoleLogger.Info($"\n=== МАТРИЦА ДОСТУПНОСТИ МОНЕТ ===");
        ConsoleLogger.Info($"{"Монета",-10} {"Доступна на",-12} {"Биржи"}");
        ConsoleLogger.Info(new string('-', 60));

        lock (_matrixLock)
        {
            foreach (var kvp in _availabilityMatrix.OrderByDescending(k => k.Value.Count))
            {
                string mark = kvp.Value.Count >= _config.Settings.MinExchangesPerSymbol ? "[OK]" : "[WAIT]";
                ConsoleColor color = kvp.Value.Count >= _config.Settings.MinExchangesPerSymbol ? ConsoleColor.Green : ConsoleColor.Yellow;
                ConsoleLogger.WriteColored($"{kvp.Key,-10} {kvp.Value.Count,-12} {mark} {string.Join(", ", kvp.Value)}", color, LogLevel.Info);
            }
        }

        ConsoleLogger.Success($"\n[OK] Рабочих монет: {AvailableSymbols.Count} из {ConfiguredSymbols.Count}");
        ConsoleLogger.Info($"     (минимум {_config.Settings.MinExchangesPerSymbol} биржи на монету)");

        if (AvailableSymbols.Count == 0)
            throw new InvalidOperationException("Ни одна монета не доступна на достаточном числе бирж.");

        ConsoleLogger.Info($"\n[WAIT] Период синхронизации стаканов (10 сек)...");
        await Task.Delay(10000, ct);

        IsReady = true;
        OnReady?.Invoke();
        _readyTcs.TrySetResult(true);
        ConsoleLogger.Success("[OK] Система готова. Торговля запущена.\n");

        // ФАЗА 2: Фоновое переподключение отставших бирж
        _ = Task.Run(async () =>
        {
            try
            {
                await BackgroundReconnectLoopAsync(ct);
            }
            catch (OperationCanceledException)
            {
                ConsoleLogger.Info("\n[INFO] Фоновое переподключение остановлено.");
            }
        }, ct);

        try
        {
            await Task.WhenAll(
                HealthCheckLoopAsync(ct),
                AnalysisLoopAsync(ct)
            );
        }
        catch (OperationCanceledException)
        {
            ConsoleLogger.Info("\n[INFO] MarketDataEngine: остановка по запросу.");
        }
    }

    private void BuildAvailabilityMatrix()
    {
        lock (_matrixLock)
        {
            _availabilityMatrix.Clear();
            foreach (var symbol in ConfiguredSymbols)
            {
                var availableOn = new List<string>();
                foreach (var ex in ConfiguredExchanges)
                {
                    // Проверяем, есть ли эта монета в списке биржи
                    if (!_exchangeSymbols[ex].Contains(symbol, StringComparer.OrdinalIgnoreCase))
                        continue;

                    var key = $"{ex}_{symbol}";
                    if (_connections.TryGetValue(key, out var state) && state.Status == ConnectionStatus.Connected)
                        availableOn.Add(ex);
                }
                _availabilityMatrix[symbol] = availableOn;
            }

            var newAvailable = _availabilityMatrix
                .Where(kvp => kvp.Value.Count >= _config.Settings.MinExchangesPerSymbol)
                .Select(kvp => kvp.Key)
                .ToList();

            var added = newAvailable.Except(AvailableSymbols).ToList();
            var removed = AvailableSymbols.Except(newAvailable).ToList();

            if (added.Count > 0)
                ConsoleLogger.Success($"  [OK] Добавлены в пул: {string.Join(", ", added)}");
            if (removed.Count > 0)
                ConsoleLogger.Warning($"  [WARN] Исключены из пула: {string.Join(", ", removed)}");

            AvailableSymbols = newAvailable;
        }
    }

    private async Task ConnectExchangeAsync(string exchange, CancellationToken ct, bool isFirstPass)
    {
        // Получаем список монет для этой биржи
        var symbols = _exchangeSymbols[exchange];
        int totalForExchange = symbols.Count;
        int current = 0;

        int baseDelay = _connectionDelays.TryGetValue(exchange, out var delay) ? delay : 100;

        foreach (var symbol in symbols)
        {
            if (ct.IsCancellationRequested)
            {
                ConsoleLogger.Warning($"  [{exchange}] Отмена подключения (осталось {totalForExchange - current} монет)");
                return;
            }

            var key = $"{exchange}_{symbol}";
            current++;

            if (_connections.TryGetValue(key, out var existing) && existing.Status == ConnectionStatus.Connected)
                continue;

            ConsoleLogger.Debug($"  [{exchange}] {symbol}: подключение...");

            try
            {
                var book = _factory.Create(exchange, new SharedSymbol(TradingMode.Spot, symbol, "USDT"), minimalDepth: 5);

                if (book == null)
                {
                    _connections[key] = new ConnectionState { Status = ConnectionStatus.Unsupported };
                    ConsoleLogger.Debug($"  [{exchange}] {symbol}: NOT SUPPORTED");
                    continue;
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));

                try
                {
                    var result = await book.StartAsync();

                    if (result.Success)
                    {
                        Books[key] = book;
                        _connections[key] = new ConnectionState
                        {
                            Status = ConnectionStatus.Connected,
                            LastSuccess = DateTime.UtcNow,
                            Book = book
                        };
                        _retryCounts.TryRemove(key, out _);
                        ConsoleLogger.Success($"  [{exchange}] {symbol}: OK");
                    }
                    else
                    {
                        _connections[key] = new ConnectionState
                        {
                            Status = ConnectionStatus.Failed,
                            LastError = result.Error?.ToString() ?? "Unknown"
                        };
                        _totalFailures++;
                        ConsoleLogger.Error($"  [{exchange}] {symbol}: FAIL - {result.Error}");
                    }
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    _connections[key] = new ConnectionState
                    {
                        Status = ConnectionStatus.Failed,
                        LastError = "Timeout (10s)"
                    };
                    _totalFailures++;
                    ConsoleLogger.Warning($"  [{exchange}] {symbol}: таймаут подключения");
                }

                try
                {
                    await Task.Delay(isFirstPass ? baseDelay : baseDelay * 2, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                _connections[key] = new ConnectionState
                {
                    Status = ConnectionStatus.Failed,
                    LastError = ex.Message.Length > 60 ? ex.Message.Substring(0, 60) : ex.Message
                };
                _totalFailures++;
                ConsoleLogger.Error($"  [{exchange}] {symbol}: EXCEPTION - {(ex.Message.Length > 50 ? ex.Message.Substring(0, 50) : ex.Message)}");
            }
        }

        ConsoleLogger.Info($"  [{exchange}] Завершено: {current}/{totalForExchange}");
    }

    private async Task BackgroundReconnectLoopAsync(CancellationToken ct)
    {
        ConsoleLogger.Info("[BackgroundReconnect] Запущен фоновый цикл переподключения...\n");

        for (int attempt = 2; attempt <= 5; attempt++)
        {
            if (ct.IsCancellationRequested) return;

            var unconnectedExchanges = ConfiguredExchanges.Where(ex =>
                _exchangeSymbols[ex].Any(symbol =>
                {
                    var key = $"{ex}_{symbol}";
                    return !_connections.TryGetValue(key, out var state) || state.Status != ConnectionStatus.Connected;
                })
            ).ToList();

            if (unconnectedExchanges.Count == 0)
            {
                ConsoleLogger.Success("[BackgroundReconnect] Все биржи подключены. Цикл завершён.");
                return;
            }

            ConsoleLogger.Warning($"\n[BackgroundReconnect] Попытка #{attempt}: переподключение бирж: {string.Join(", ", unconnectedExchanges)}");

            try { await Task.Delay(3000, ct); }
            catch (OperationCanceledException) { return; }

            var retryTasks = unconnectedExchanges.Select(async exchange =>
            {
                await ConnectExchangeAsync(exchange, ct, isFirstPass: false);
            });

            try { await Task.WhenAll(retryTasks); }
            catch (OperationCanceledException) { return; }

            BuildAvailabilityMatrix();
            ConsoleLogger.Info($"[BackgroundReconnect] Рабочих монет в пуле: {AvailableSymbols.Count} из {ConfiguredSymbols.Count}");
        }

        ConsoleLogger.Info("[BackgroundReconnect] Лимит попыток исчерпан. Оставшиеся биржи будут обрабатываться HealthCheck.");
    }

    private async Task HealthCheckLoopAsync(CancellationToken ct)
    {
        ConsoleLogger.Info($"[HealthCheck] Проверка каждые {_config.Settings.HealthCheckIntervalSeconds}с\n");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_config.Settings.HealthCheckIntervalSeconds * 1000, ct);
            }
            catch (OperationCanceledException) { break; }

            var now = DateTime.UtcNow;
            var toReconnect = new List<string>();

            foreach (var kvp in _connections)
            {
                var key = kvp.Key;
                var state = kvp.Value;

                if (state.Status == ConnectionStatus.Connected)
                {
                    var book = Books.GetValueOrDefault(key);
                    if (book != null)
                    {
                        if (book.Status != OrderBookStatus.Synced)
                        {
                            ConsoleLogger.Warning($"[WARN] [{now:HH:mm:ss}] {key}: статус {book.Status}");
                            toReconnect.Add(key);
                        }
                        else if ((now - state.LastSuccess).TotalSeconds > _config.Settings.StaleThresholdSeconds)
                        {
                            ConsoleLogger.Warning($"[WARN] [{now:HH:mm:ss}] {key}: нет обновлений {(now - state.LastSuccess).TotalSeconds:F0}с");
                            toReconnect.Add(key);
                        }
                    }
                    else
                    {
                        toReconnect.Add(key);
                    }
                }
                else if (state.Status == ConnectionStatus.Failed || state.Status == ConnectionStatus.Disconnected)
                {
                    _retryCounts.TryGetValue(key, out var retries);
                    int backoff = Math.Min(2 * (1 << retries), 60);
                    if ((now - state.LastAttempt).TotalSeconds >= backoff)
                        toReconnect.Add(key);
                }
            }

            if (toReconnect.Count > 0)
            {
                ConsoleLogger.Info($"\n[TOOL] [{now:HH:mm:ss}] Переподключение {toReconnect.Count} соединений...");
                foreach (var key in toReconnect)
                    await ReconnectAsync(key, ct);
            }
        }
    }

    private async Task ReconnectAsync(string key, CancellationToken ct)
    {
        var parts = key.Split('_');
        if (parts.Length != 2) return;
        string exchange = parts[0];
        string symbol = parts[1];

        if (Books.TryRemove(key, out var oldBook))
            try { await oldBook.StopAsync(); } catch { }

        _retryCounts.TryGetValue(key, out var retries);
        _retryCounts[key] = retries + 1;

        var state = new ConnectionState { Status = ConnectionStatus.Connecting, LastAttempt = DateTime.UtcNow };
        _connections[key] = state;

        try
        {
            var book = _factory.Create(exchange, new SharedSymbol(TradingMode.Spot, symbol, "USDT"), minimalDepth: 5);
            if (book == null) { state.Status = ConnectionStatus.Unsupported; return; }

            var result = await book.StartAsync();
            if (result.Success)
            {
                Books[key] = book;
                state.Status = ConnectionStatus.Connected;
                state.LastSuccess = DateTime.UtcNow;
                state.LastError = null;
                _retryCounts.TryRemove(key, out _);
                _totalReconnections++;
                ConsoleLogger.Success($"  [OK] {key} переподключено (попытка #{retries + 1})");
                BuildAvailabilityMatrix();
            }
            else
            {
                state.Status = ConnectionStatus.Failed;
                state.LastError = result.Error?.ToString() ?? "Unknown";
                ConsoleLogger.Error($"  [ERR] {key}: {state.LastError}");
            }
        }
        catch (Exception ex)
        {
            state.Status = ConnectionStatus.Failed;
            state.LastError = ex.Message.Length > 60 ? ex.Message.Substring(0, 60) : ex.Message;
            ConsoleLogger.Error($"  [ERR] {key}: {state.LastError}");
        }
    }

    private async Task AnalysisLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct);
                AnalyzeMarket();
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                ConsoleLogger.Error($"[AnalysisLoop ERROR] {ex.Message}");
            }
        }
    }

    private void AnalyzeMarket()
    {
        foreach (var symbol in AvailableSymbols)
        {
            var prices = new Dictionary<string, decimal>();
            foreach (var ex in ConfiguredExchanges)
            {
                // Проверяем, есть ли эта монета в списке биржи
                if (!_exchangeSymbols[ex].Contains(symbol, StringComparer.OrdinalIgnoreCase))
                    continue;

                var key = $"{ex}_{symbol}";
                if (Books.TryGetValue(key, out var book) && book.Status == OrderBookStatus.Synced)
                {
                    var bid = book.BestBid?.Price ?? 0m;
                    var ask = book.BestAsk?.Price ?? 0m;
                    if (bid > 0 && ask > 0)
                    {
                        prices[ex] = (bid + ask) / 2m;
                        if (_connections.TryGetValue(key, out var st)) st.LastSuccess = DateTime.UtcNow;
                    }
                }
            }

            if (prices.Count < _config.Settings.MinExchangesPerSymbol) continue;
            var vals = prices.Values.ToList();
            decimal median = GetMedian(vals);
            decimal stdDev = GetStdDev(vals, median);
            if (stdDev < (median * 0.0005m)) continue;

            foreach (var kvp in prices)
            {
                decimal zScore = (kvp.Value - median) / stdDev;
                if (Math.Abs(zScore) >= _config.Settings.ZScoreThreshold)
                {
                    OnArbSignal?.Invoke(new ArbSignal
                    {
                        Timestamp = DateTime.UtcNow,
                        Symbol = symbol,
                        Exchange = kvp.Key,
                        Price = kvp.Value,
                        Median = median,
                        StdDev = stdDev,
                        ZScore = zScore,
                        Direction = zScore > 0 ? "OVERPRICED" : "UNDERPRICED",
                        Book = Books.GetValueOrDefault($"{kvp.Key}_{symbol}")
                    });
                }
            }
        }
    }

    public List<ExchangeBookData> GetMarketSnapshot(string symbol)
    {
        var result = new List<ExchangeBookData>();
        foreach (var ex in ConfiguredExchanges)
        {
            if (!_exchangeSymbols[ex].Contains(symbol, StringComparer.OrdinalIgnoreCase))
                continue;

            var key = $"{ex}_{symbol}";
            if (Books.TryGetValue(key, out var book) && book.Status == OrderBookStatus.Synced)
            {
                var bid = book.BestBid;
                var ask = book.BestAsk;
                if (bid != null && ask != null && bid.Price > 0 && ask.Price > 0)
                {
                    result.Add(new ExchangeBookData
                    {
                        Exchange = ex,
                        Price = (bid.Price + ask.Price) / 2m,
                        Bid = bid.Price,
                        Ask = ask.Price,
                        BidQty = bid.Quantity,
                        AskQty = ask.Quantity
                    });
                }
            }
        }
        return result.Count >= _config.Settings.MinExchangesPerSymbol ? result : null;
    }

    public (int Connected, int Failed, int Reconns, int Failures, int ActiveSymbols) GetStats()
    {
        int connected = _connections.Count(c => c.Value.Status == ConnectionStatus.Connected);
        int failed = _connections.Count(c => c.Value.Status == ConnectionStatus.Failed);
        return (connected, failed, _totalReconnections, _totalFailures, AvailableSymbols.Count);
    }

    private decimal GetMedian(List<decimal> v)
    {
        var s = v.OrderBy(x => x).ToList();
        int m = s.Count / 2;
        return s.Count % 2 == 0 ? (s[m - 1] + s[m]) / 2m : s[m];
    }

    private decimal GetStdDev(List<decimal> v, decimal median) =>
        (decimal)Math.Sqrt((double)(v.Sum(x => (x - median) * (x - median)) / v.Count));
}

public class ConnectionState
{
    public ConnectionStatus Status;
    public DateTime LastSuccess;
    public DateTime LastAttempt;
    public string? LastError;
    public ISymbolOrderBook? Book;
}

public enum ConnectionStatus { Connecting, Connected, Failed, Disconnected, Unsupported }

public class ExchangeBookData
{
    public string Exchange = "";
    public decimal Price, Bid, Ask, BidQty, AskQty;
}

public class ArbSignal
{
    public DateTime Timestamp;
    public string Symbol = "";
    public string Exchange = "";
    public string Direction = "";
    public decimal Price, Median, StdDev, ZScore;
    public ISymbolOrderBook? Book;
}