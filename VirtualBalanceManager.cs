// Version: 1.3.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TradeBot.Core;

public class VirtualBalanceManager
{
    private readonly Dictionary<string, Dictionary<string, decimal>> _balances;
    private readonly string _configPath;
    private readonly object _lock = new object();

    private readonly object _balanceLock = new object();

    public VirtualBalanceManager(string configPath)
    {
        _configPath = configPath;
        _balances = LoadBalances();
    }

    private Dictionary<string, Dictionary<string, decimal>> LoadBalances()
    {
        if (!File.Exists(_configPath))
        {
            ConsoleLogger.Error($"[VirtualBalanceManager] Файл {_configPath} не найден!");
            return new Dictionary<string, Dictionary<string, decimal>>();
        }

        var json = File.ReadAllText(_configPath);
        var config = JsonSerializer.Deserialize<VirtualBalanceConfig>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        return config?.Exchanges ?? new Dictionary<string, Dictionary<string, decimal>>();
    }

    public Dictionary<string, decimal> GetBalances(string exchange)
    {
        lock (_lock)
        {
            if (_balances.TryGetValue(exchange, out var exchangeBalances))
            {
                return new Dictionary<string, decimal>(exchangeBalances);
            }
            return new Dictionary<string, decimal>();
        }
    }

    public bool UpdateBalance(string exchange, string currency, decimal amount)
    {
        lock (_lock)
        {
            if (!_balances.ContainsKey(exchange))
            {
                _balances[exchange] = new Dictionary<string, decimal>();
            }

            if (!_balances[exchange].ContainsKey(currency))
            {
                _balances[exchange][currency] = 0;
            }

            _balances[exchange][currency] += amount;

            if (_balances[exchange][currency] < 0)
            {
                ConsoleLogger.Warning($"[VirtualBalanceManager] {exchange}: баланс {currency} стал отрицательным: {_balances[exchange][currency]}");
                return false;
            }

            SaveBalances();
            return true;
        }
    }

    private void SaveBalances()
    {
        var config = new VirtualBalanceConfig
        {
            Enabled = true,
            Exchanges = _balances
        };

        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_configPath, json);
    }

    public decimal GetTotalValueUsd(string exchange, Dictionary<string, decimal> prices)
    {
        lock (_lock)
        {
            if (!_balances.ContainsKey(exchange)) return 0;

            decimal total = 0;
            foreach (var kvp in _balances[exchange])
            {
                if (kvp.Key == "USDT")
                {
                    total += kvp.Value;
                }
                else if (prices.TryGetValue(kvp.Key, out var price))
                {
                    total += kvp.Value * price;
                }
            }
            return total;
        }
    }

    /// <summary>
    /// Атомарная операция обновления баланса.
    /// Возвращает false, если баланс ушёл бы в минус.
    /// </summary>
    public bool TryUpdateBalance(string exchange, string currency, decimal delta)
    {
        lock (_balanceLock)
        {
            if (!_balances.TryGetValue(exchange, out var exchangeBalances))
            {
                exchangeBalances = new Dictionary<string, decimal>();
                _balances[exchange] = exchangeBalances;
            }

            if (!exchangeBalances.TryGetValue(currency, out var currentBalance))
            {
                currentBalance = 0;
            }

            decimal newBalance = currentBalance + delta;

            // Защита от отрицательных балансов (с небольшим допуском на погрешность округления)
            if (newBalance < -0.00000001m)
            {
                ConsoleLogger.Error($"[VirtualBalanceManager] ОТКАЗ: {exchange} {currency} {delta:+0.000000;-0.000000} привело бы к отрицательному балансу {newBalance:F8}. Операция отклонена.");
                return false;
            }

            exchangeBalances[currency] = newBalance;
            return true;
        }
    }

    /// <summary>
    /// Атомарная проверка и списание нескольких валют.
    /// Все операции выполняются вместе: либо все проходят, либо ни одной.
    /// </summary>
    public bool TryExecuteBatch(Dictionary<string, Dictionary<string, decimal>> operations)
    {
        lock (_balanceLock)
        {
            // Шаг 1: Проверяем все операции
            foreach (var exchangeOp in operations)
            {
                var exchange = exchangeOp.Key;
                if (!_balances.TryGetValue(exchange, out var exchangeBalances))
                {
                    exchangeBalances = new Dictionary<string, decimal>();
                    _balances[exchange] = exchangeBalances;
                }

                foreach (var currencyOp in exchangeOp.Value)
                {
                    var currency = currencyOp.Key;
                    var delta = currencyOp.Value;

                    if (!exchangeBalances.TryGetValue(currency, out var currentBalance))
                    {
                        currentBalance = 0;
                    }

                    decimal newBalance = currentBalance + delta;
                    if (newBalance < -0.00000001m)
                    {
                        ConsoleLogger.Error($"[VirtualBalanceManager] ОТКАЗ batch: {exchange} {currency} {delta:+0.000000;-0.000000} привело бы к {newBalance:F8}");
                        return false;
                    }
                }
            }

            // Шаг 2: Применяем все операции
            foreach (var exchangeOp in operations)
            {
                var exchange = exchangeOp.Key;
                var exchangeBalances = _balances[exchange];

                foreach (var currencyOp in exchangeOp.Value)
                {
                    var currency = currencyOp.Key;
                    var delta = currencyOp.Value;

                    if (!exchangeBalances.TryGetValue(currency, out var currentBalance))
                    {
                        currentBalance = 0;
                    }

                    exchangeBalances[currency] = currentBalance + delta;
                }
            }

            return true;
        }
    }
}