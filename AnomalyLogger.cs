// ============================================================
// TradeBot - Z-Score Arbitrage Bot
// File: AnomalyLogger.cs
// Version: 1.3.1
// Description: Модуль обнаружения аномалий и генерации торговых сигналов.
//              Логирование цен в момент SIG_OPEN и SIG_CLOSE для анализа mean reversion.
//              Дедупликация XSPREAD — по символу (а не по паре бирж), cooldown 5 сек.
// ============================================================
using CryptoClients.Net.Enums;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

public class AnomalyLogger
{
    private readonly MarketDataEngine _engine;
    private readonly BotConfig _config;
    private readonly string _csvPath;
    private readonly string _analysisCsvPath;
    private StreamWriter _anomaliesWriter;
    private StreamWriter _analysisWriter;
    private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);
    private readonly SemaphoreSlim _analysisLock = new SemaphoreSlim(1, 1);

    private readonly Dictionary<string, decimal> _emaZ = new();
    private readonly Dictionary<string, DateTime> _liveSignals = new();
    private readonly Dictionary<string, DateTime> _xspreadCooldowns = new();

    // Cooldown для XSPREAD — по символу, 5 секунд
    private const int XSpreadCooldownSeconds = 5;

    public event Action<TradeSignal>? OnTradeSignal;

    public AnomalyLogger(MarketDataEngine engine, BotConfig config, string outputDir)
    {
        _engine = engine;
        _config = config;
        Directory.CreateDirectory(outputDir);

        _csvPath = Path.Combine(outputDir, $"anomalies_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
        _analysisCsvPath = Path.Combine(outputDir, $"analysis_log_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
    }

    public async Task RunAsync(CancellationToken ct)
    {
        // Инициализация anomalies файла
        var anomaliesFs = new FileStream(_csvPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        _anomaliesWriter = new StreamWriter(anomaliesFs, System.Text.Encoding.UTF8) { AutoFlush = true };

        await _anomaliesWriter.WriteLineAsync("Timestamp;Type;Symbol;Ex1;Ex2;Detail");
        // TRIANGLE записи будут иметь формат:
        // Timestamp;TRIANGLE;SYMBOL;EXCHANGE;-;symbol=... btc=... eth=... spread_btc=...% spread_eth=...% fees=0.3%

        // Инициализация analysis файла
        var analysisFs = new FileStream(_analysisCsvPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        _analysisWriter = new StreamWriter(analysisFs, System.Text.Encoding.UTF8) { AutoFlush = true };
        await _analysisWriter.WriteLineAsync("Timestamp;EventType;Symbol;SignalExchange;Direction;Price_Signal;Avg_Price_Others;Deviation_Pct;Lived_Seconds");

        ConsoleLogger.Info($"[AnomalyLogger] Запущен. Файл: {_csvPath}");
        ConsoleLogger.Info($"[AnalysisLogger] Запущен. Файл: {_analysisCsvPath}");
        ConsoleLogger.Info($" Порог XSPREAD: {_config.Settings.XSpreadThreshold}%, мин.отклонение: {_config.Settings.MinDeviationPct}%, Z-open: {_config.Settings.ZScoreThreshold}");
        ConsoleLogger.Info($" XSPREAD cooldown: {XSpreadCooldownSeconds}с (по символу)\n");

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1000, ct);
                    await ScanAsync(ct);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    ConsoleLogger.Error($"[AnomalyLogger ERROR] Ошибка в цикле сканирования: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            ConsoleLogger.Info($"[AnomalyLogger] Остановлен. Открытых сигналов: {_liveSignals.Count}");
        }
        finally
        {
            try
            {
                await _anomaliesWriter.FlushAsync();
                _anomaliesWriter.Dispose();
                await _analysisWriter.FlushAsync();
                _analysisWriter.Dispose();
            }
            catch { }
        }
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        if (!_engine.IsReady) return;

        // === Z-SCORE аномалии (SIG_OPEN / SIG_CLOSE) ===
        foreach (var symbol in _engine.AvailableSymbols)
        {
            var snapshot = _engine.GetMarketSnapshot(symbol);
            if (snapshot == null || snapshot.Count < _config.Settings.MinExchangesPerSymbol) continue;

            var prices = snapshot.Select(s => s.Price).ToList();
            decimal median = Median(prices);
            decimal stdDev = StdDev(prices, median);

            if (stdDev == 0) continue;

            foreach (var s in snapshot)
            {
                decimal z = (s.Price - median) / stdDev;
                string emaKey = $"{symbol}_{s.Exchange}";

                if (!_emaZ.ContainsKey(emaKey))
                    _emaZ[emaKey] = z;

                decimal ema = _emaZ[emaKey];
                _emaZ[emaKey] = ema + _config.Settings.EmaAlpha * (z - ema);

                decimal zNorm = z - ema;
                decimal devPct = ((s.Price - median) / median) * 100m;

                if (Math.Abs(zNorm) >= _config.Settings.ZScoreThreshold && Math.Abs(devPct) >= _config.Settings.MinDeviationPct)
                {
                    string dir = zNorm > 0 ? "O" : "U";
                    string sigKey = $"{symbol}_{s.Exchange}_{dir}";

                    if (!_liveSignals.ContainsKey(sigKey))
                    {
                        _liveSignals[sigKey] = DateTime.UtcNow;

                        await WriteAsync(ct, "SIG_OPEN", symbol, s.Exchange, "-",
                            $"z={z:F2} ema={_emaZ[emaKey]:F2} zNorm={zNorm:F2} dev={devPct:+0.000;-0.000}%");

                        await LogSignalOpenAsync(ct, symbol, s.Exchange, dir, z, zNorm, devPct);

                        ConsoleLogger.Debug($": [{DateTime.UtcNow:HH:mm:ss}] SIG_OPEN {symbol} {s.Exchange} {dir} zNorm={zNorm:F2} dev={devPct:+0.000}%");
                    }
                }
            }
        }

        // === Проверка закрытия сигналов ===
        decimal closeThreshold = _config.Settings.ZScoreThreshold - 0.5m;
        var deadKeys = new List<string>();

        foreach (var kvp in _liveSignals)
        {
            if (!kvp.Key.Contains('_')) continue;

            var parts = kvp.Key.Split('_');
            if (parts.Length < 3) continue;

            string sigSymbol = parts[0];
            string sigEx = parts[1];
            string sigDir = parts[2];

            var snapshot = _engine.GetMarketSnapshot(sigSymbol);
            if (snapshot == null) continue;

            var sigBook = snapshot.FirstOrDefault(s => s.Exchange == sigEx);
            if (sigBook == null) continue;

            var prices = snapshot.Select(s => s.Price).ToList();
            decimal median = Median(prices);
            decimal stdDev = StdDev(prices, median);

            if (stdDev == 0) continue;

            decimal z = (sigBook.Price - median) / stdDev;
            string emaKey = $"{sigSymbol}_{sigEx}";

            if (!_emaZ.ContainsKey(emaKey)) continue;

            decimal ema = _emaZ[emaKey];
            decimal zNorm = z - ema;

            if (Math.Abs(zNorm) < closeThreshold)
            {
                deadKeys.Add(kvp.Key);
                var dur = (DateTime.UtcNow - kvp.Value).TotalSeconds;

                await WriteAsync(ct, "SIG_CLOSE", sigSymbol, sigEx, sigDir, $"lived={dur:F0}s");
                await LogSignalCloseAsync(ct, sigSymbol, sigEx, sigDir, (int)dur);

                ConsoleLogger.Debug($": [{DateTime.UtcNow:HH:mm:ss}] SIG_CLOSE {sigSymbol} {sigEx} {sigDir} lived={dur:F0}s");
            }
        }

        foreach (var k in deadKeys) _liveSignals.Remove(k);

        // === XSPREAD (межбиржевой спред) ===
        foreach (var symbol in _engine.AvailableSymbols)
        {
            var snapshot = _engine.GetMarketSnapshot(symbol);
            if (snapshot == null || snapshot.Count < 2) continue;

            decimal bestBid = snapshot.Max(s => s.Bid);
            decimal bestAsk = snapshot.Min(s => s.Ask);

            if (bestBid == 0 || bestAsk == 0) continue;

            var bidEx = snapshot.First(s => s.Bid == bestBid).Exchange;
            var askEx = snapshot.First(s => s.Ask == bestAsk).Exchange;

            if (bidEx == askEx) continue;

            // Формула crossSpread:
            // bestAsk - bestBid < 0, когда есть спред (bestBid > bestAsk)
            // crossSpread отрицательный → условие crossSpread < XSpreadThreshold срабатывает
            decimal crossSpread = (bestAsk - bestBid) / bestBid * 100m;

            if (crossSpread < _config.Settings.XSpreadThreshold)
            {
                // ДЕДУПЛИКАЦИЯ ПО СИМВОЛУ (не по паре бирж!)
                // Это решает проблему: ExecutionBot отбрасывает неторгуемые биржи,
                // но дедупликация не должна блокировать повторные сигналы по той же монете.
                if (_xspreadCooldowns.TryGetValue(symbol, out var lastTime) &&
                    (DateTime.UtcNow - lastTime).TotalSeconds < XSpreadCooldownSeconds)
                    continue;

                _xspreadCooldowns[symbol] = DateTime.UtcNow;

                await WriteXSpreadAsync(ct, symbol, bidEx, askEx, bestBid, bestAsk, crossSpread);

                // === НОВОЕ: Логирование треугольных спредов ===
                // Проверяем треугольные спреды на обеих биржах
                //await LogTriangleSpreadsAsync(ct, symbol, askEx, bestAsk);  // биржа покупки
                //await LogTriangleSpreadsAsync(ct, symbol, bidEx, bestBid);  // биржа продажи

            }


        }


    }

    private async Task LogSignalOpenAsync(CancellationToken ct, string symbol, string exchange, string direction, decimal zScore, decimal zNorm, decimal devPct)
    {
        try
        {
            var snapshot = _engine.GetMarketSnapshot(symbol);
            if (snapshot == null || snapshot.Count == 0) return;

            var signalBook = snapshot.FirstOrDefault(s => s.Exchange == exchange);
            if (signalBook == null) return;

            decimal signalPrice = direction == "O" ? signalBook.Ask : signalBook.Bid;

            var otherBooks = snapshot.Where(s => s.Exchange != exchange).ToList();
            if (otherBooks.Count == 0) return;

            decimal avgPrice = otherBooks.Average(s => direction == "O" ? s.Ask : s.Bid);
            decimal deviationPct = ((signalPrice - avgPrice) / avgPrice) * 100m;

            var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff};S;{symbol};{exchange};{direction};" +
                       $"{signalPrice:F6};{avgPrice:F6};{deviationPct:+0.000;-0.000};0";

            await _analysisLock.WaitAsync();
            try { await _analysisWriter.WriteLineAsync(line); }
            finally { _analysisLock.Release(); }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[AnalysisLogger] Ошибка в LogSignalOpenAsync: {ex.Message}");
        }
    }

    private async Task LogSignalCloseAsync(CancellationToken ct, string symbol, string exchange, string direction, int livedSeconds)
    {
        try
        {
            var snapshot = _engine.GetMarketSnapshot(symbol);
            if (snapshot == null || snapshot.Count == 0) return;

            var signalBook = snapshot.FirstOrDefault(s => s.Exchange == exchange);
            if (signalBook == null) return;

            decimal signalPrice = direction == "O" ? signalBook.Ask : signalBook.Bid;

            var otherBooks = snapshot.Where(s => s.Exchange != exchange).ToList();
            if (otherBooks.Count == 0) return;

            decimal avgPrice = otherBooks.Average(s => direction == "O" ? s.Ask : s.Bid);
            decimal deviationPct = ((signalPrice - avgPrice) / avgPrice) * 100m;

            var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff};C;{symbol};{exchange};{direction};" +
                       $"{signalPrice:F6};{avgPrice:F6};{deviationPct:+0.000;-0.000};{livedSeconds}";

            await _analysisLock.WaitAsync();
            try { await _analysisWriter.WriteLineAsync(line); }
            finally { _analysisLock.Release(); }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"[AnalysisLogger] Ошибка в LogSignalCloseAsync: {ex.Message}");
        }
    }

    private async Task WriteAsync(CancellationToken ct, string type, string symbol, string ex1, string ex2, string detail)
    {
        await _lock.WaitAsync();
        try
        {
            await _anomaliesWriter.WriteLineAsync($"{DateTime.UtcNow:HH:mm:ss.fff};{type};{symbol};{ex1};{ex2};{detail}");
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task WriteXSpreadAsync(CancellationToken ct, string symbol, string bidEx, string askEx, decimal bestBid, decimal bestAsk, decimal crossSpread)
    {
        decimal edge = -crossSpread;

        await WriteAsync(ct, "XSPREAD", symbol, askEx, bidEx,
            $"buy@{askEx}={bestAsk:F4} sell@{bidEx}={bestBid:F4} edge=+{edge:F3}%");

        ConsoleLogger.Success($"? [{DateTime.UtcNow:HH:mm:ss}] {symbol}: {askEx} -> {bidEx} buy@{bestAsk:F4} sell@{bestBid:F4} edge=+{edge:F3}%");

        if (edge >= _config.Settings.MinEdgePct)
        {
            OnTradeSignal?.Invoke(new TradeSignal
            {
                Type = "XSPREAD",
                Symbol = symbol,
                BuyExchange = askEx,
                SellExchange = bidEx,
                BuyPrice = bestAsk,
                SellPrice = bestBid,
                EdgePct = edge,
                Timestamp = DateTime.UtcNow
            });
        }
    }

    /// <summary>
    /// Рассчитывает треугольные спреды для монеты на конкретной бирже.
    /// Проверяет пути: монета → BTC → USDT и монета → ETH → USDT
    /// </summary>
    private async Task LogTriangleSpreadsAsync(CancellationToken ct, string symbol, string exchange, decimal symbolPrice)
    {
        try
        {
            var snapshot = _engine.GetMarketSnapshot(symbol);
            if (snapshot == null) return;

            var exchangeBook = snapshot.FirstOrDefault(s => s.Exchange == exchange);
            if (exchangeBook == null) return;

            // Получаем цены базовых валют (BTC, ETH) на той же бирже
            var btcSnapshot = _engine.GetMarketSnapshot("BTC");
            var ethSnapshot = _engine.GetMarketSnapshot("ETH");

            if (btcSnapshot == null || ethSnapshot == null) return;

            var btcBook = btcSnapshot.FirstOrDefault(s => s.Exchange == exchange);
            var ethBook = ethSnapshot.FirstOrDefault(s => s.Exchange == exchange);

            if (btcBook == null || ethBook == null) return;

            // Проверяем, есть ли пары symbol/BTC и symbol/ETH
            // В текущей архитектуре мы работаем только с USDT-парами
            // Поэтому рассчитываем кросс-курсы через USDT

            // Путь 1: symbol → USDT → BTC → USDT (бессмысленно, т.к. круг)
            // Путь 2: symbol → USDT (прямая продажа)
            // Путь 3: symbol → BTC (если есть пара symbol/BTC) → USDT

            // Для упрощения: считаем спред между прямой ценой и расчетной через BTC/ETH

            // Расчетная цена symbol через BTC:
            // symbol/BTC = symbol/USDT ÷ BTC/USDT
            decimal calculatedPriceViaBtc = symbolPrice / btcBook.Price;
            decimal spreadViaBtc = ((symbolPrice - calculatedPriceViaBtc) / calculatedPriceViaBtc) * 100m;

            // Расчетная цена symbol через ETH:
            decimal calculatedPriceViaEth = symbolPrice / ethBook.Price;
            decimal spreadViaEth = ((symbolPrice - calculatedPriceViaEth) / calculatedPriceViaEth) * 100m;

            // Комиссии: 3 операции × 0.1% = 0.3%
            decimal totalFees = 0.3m;

            // Логируем только если спред > комиссий
            if (Math.Abs(spreadViaBtc) > totalFees || Math.Abs(spreadViaEth) > totalFees)
            {
                string detail = $"symbol={symbolPrice:F6} btc={btcBook.Price:F2} eth={ethBook.Price:F2} " +
                               $"spread_btc={spreadViaBtc:+0.000;-0.000}% spread_eth={spreadViaEth:+0.000;-0.000}% " +
                               $"fees={totalFees}%";

                await WriteAsync(ct, "TRIANGLE", symbol, exchange, "-", detail);

                ConsoleLogger.Info($"[Triangle] {symbol} на {exchange}: спред через BTC={spreadViaBtc:+0.000}%, через ETH={spreadViaEth:+0.000}% (комиссии {totalFees}%)");
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Debug($"[Triangle] Ошибка расчета спредов для {symbol} на {exchange}: {ex.Message}");
        }
    }

    private static decimal Median(List<decimal> v)
    {
        var s = v.OrderBy(x => x).ToList();
        int m = s.Count / 2;
        return s.Count % 2 == 0 ? (s[m - 1] + s[m]) / 2m : s[m];
    }

    private static decimal StdDev(List<decimal> v, decimal mean)
    {
        if (v.Count < 2) return 0;
        decimal sum = v.Sum(x => (x - mean) * (x - mean));
        return (decimal)Math.Sqrt((double)(sum / (v.Count - 1)));
    }
}