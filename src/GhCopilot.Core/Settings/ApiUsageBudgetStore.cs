using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GhCopilot.Core.Settings
{
    public sealed class ApiBudgetPolicy
    {
        [JsonPropertyName("dailyLimitUsd")]
        public double DailyLimitUsd { get; set; } = 0.0;

        [JsonPropertyName("monthlyLimitUsd")]
        public double MonthlyLimitUsd { get; set; } = 0.0;

        [JsonPropertyName("warnThresholdPercent")]
        public int WarnThresholdPercent { get; set; } = 80;

        [JsonPropertyName("blockOnExceed")]
        public bool BlockOnExceed { get; set; } = false;

        public void Normalize()
        {
            if (double.IsNaN(DailyLimitUsd) || double.IsInfinity(DailyLimitUsd) || DailyLimitUsd < 0)
                DailyLimitUsd = 0.0;
            if (double.IsNaN(MonthlyLimitUsd) || double.IsInfinity(MonthlyLimitUsd) || MonthlyLimitUsd < 0)
                MonthlyLimitUsd = 0.0;
            if (WarnThresholdPercent < 50) WarnThresholdPercent = 50;
            if (WarnThresholdPercent > 100) WarnThresholdPercent = 100;
        }
    }

    public sealed class ApiUsageRecord
    {
        [JsonPropertyName("timestampUtc")]
        public string TimestampUtc { get; set; } = string.Empty;

        [JsonPropertyName("provider")]
        public string Provider { get; set; } = string.Empty;

        [JsonPropertyName("modelId")]
        public string ModelId { get; set; } = string.Empty;

        [JsonPropertyName("promptTokens")]
        public int PromptTokens { get; set; }

        [JsonPropertyName("responseTokens")]
        public int ResponseTokens { get; set; }

        [JsonPropertyName("estimatedCostUsd")]
        public double EstimatedCostUsd { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("operation")]
        public string Operation { get; set; } = string.Empty;
    }

    public sealed class ApiBudgetStatus
    {
        public double TodayCostUsd { get; set; }
        public int TodayRequests { get; set; }
        public long TodayInputTokens { get; set; }
        public long TodayOutputTokens { get; set; }

        public double MonthCostUsd { get; set; }
        public int MonthRequests { get; set; }
        public long MonthInputTokens { get; set; }
        public long MonthOutputTokens { get; set; }

        public double TotalCostUsd { get; set; }
        public int TotalRequests { get; set; }

        public ApiBudgetPolicy Policy { get; set; } = new ApiBudgetPolicy();
        public bool IsWarning { get; set; }
        public bool IsBlocked { get; set; }
        public string StatusMessage { get; set; } = string.Empty;
        public List<Dictionary<string, object>> ModelBreakdown { get; set; } = new List<Dictionary<string, object>>();

        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["ok"] = true,
            ["todayCostUsd"] = Math.Round(TodayCostUsd, 6),
            ["todayRequests"] = TodayRequests,
            ["todayInputTokens"] = TodayInputTokens,
            ["todayOutputTokens"] = TodayOutputTokens,
            ["monthCostUsd"] = Math.Round(MonthCostUsd, 6),
            ["monthRequests"] = MonthRequests,
            ["monthInputTokens"] = MonthInputTokens,
            ["monthOutputTokens"] = MonthOutputTokens,
            ["totalCostUsd"] = Math.Round(TotalCostUsd, 6),
            ["totalRequests"] = TotalRequests,
            ["dailyLimitUsd"] = Math.Round(Policy.DailyLimitUsd, 4),
            ["monthlyLimitUsd"] = Math.Round(Policy.MonthlyLimitUsd, 4),
            ["warnThresholdPercent"] = Policy.WarnThresholdPercent,
            ["blockOnExceed"] = Policy.BlockOnExceed,
            ["isWarning"] = IsWarning,
            ["isBlocked"] = IsBlocked,
            ["statusMessage"] = StatusMessage ?? string.Empty,
            ["modelBreakdown"] = ModelBreakdown ?? new List<Dictionary<string, object>>()
        };
    }

    /// <summary>
    /// Persistent BYOK API usage ledger and daily/monthly spending budget controls shared by Archie & Mantis.
    /// </summary>
    public static class ApiUsageBudgetStore
    {
        private static readonly object IoLock = new object();
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions { WriteIndented = true };

        private static readonly Dictionary<string, (double InPer1M, double OutPer1M)> PricingPer1M =
            new Dictionary<string, (double, double)>(StringComparer.OrdinalIgnoreCase)
            {
                ["gemini-3.5-flash-lite"] = (0.30, 2.50),
                ["gemini-2.5-flash"] = (0.30, 2.50),
                ["gemini-3.8-flash"] = (0.75, 3.75),
                ["gemini-2.5-pro"] = (1.25, 10.00),
                ["gemini-4-hydrogen"] = (1.50, 7.50),
                ["gemini-3.1-pro-preview"] = (2.00, 12.00),
                ["gemini-4-neon"] = (3.00, 15.00),
                ["gemini-4-argon"] = (4.00, 20.00),
                ["gemini-4-carbon"] = (4.00, 20.00),
                ["gpt-4.1-mini"] = (0.40, 1.60),
                ["gpt-4.1"] = (2.00, 8.00),
                ["gpt-4o-mini"] = (0.15, 0.60),
                ["gpt-4o"] = (2.50, 10.00),
                ["claude-3-5-haiku-latest"] = (0.80, 4.00),
                ["claude-3-7-sonnet-latest"] = (3.00, 15.00),
                ["claude-sonnet-4-20250514"] = (3.00, 15.00),
                ["llama-3.3-70b-versatile"] = (0.59, 0.79),
                ["llama3.2"] = (0.0, 0.0)
            };

        public static string GetDefaultLedgerPath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "BIMCommandCenter", "logs", "api_usage_ledger.jsonl");
        }

        public static string GetDefaultBudgetPolicyPath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "BIMCommandCenter", "api_budget.json");
        }

        public static bool IsLocalZeroCostEndpoint(string? provider, string? customEndpointUrl)
        {
            string prov = (provider ?? string.Empty).Trim();
            if (string.Equals(prov, "Ollama", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prov, "Local", StringComparison.OrdinalIgnoreCase))
                return true;

            string ep = (customEndpointUrl ?? string.Empty).Trim();
            if (ep.IndexOf("localhost", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ep.IndexOf("127.0.0.1", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            return false;
        }

        public static double EstimateCostUsd(string? modelId, string? provider, int promptTokens, int responseTokens, string? customEndpointUrl = null)
        {
            if (promptTokens <= 0 && responseTokens <= 0) return 0.0;
            if (IsLocalZeroCostEndpoint(provider, customEndpointUrl)) return 0.0;

            string m = (modelId ?? string.Empty).Trim();
            if (m.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                m = m.Substring("models/".Length);

            if (PricingPer1M.TryGetValue(m, out var exact))
            {
                return ((Math.Max(0, promptTokens) * exact.InPer1M) + (Math.Max(0, responseTokens) * exact.OutPer1M)) / 1_000_000.0;
            }

            string low = m.ToLowerInvariant();
            if (low.Contains("flash-lite") || low.Contains("flash"))
                return ((Math.Max(0, promptTokens) * 0.30) + (Math.Max(0, responseTokens) * 2.50)) / 1_000_000.0;
            if (low.Contains("hydrogen"))
                return ((Math.Max(0, promptTokens) * 1.50) + (Math.Max(0, responseTokens) * 7.50)) / 1_000_000.0;
            if (low.Contains("neon"))
                return ((Math.Max(0, promptTokens) * 3.00) + (Math.Max(0, responseTokens) * 15.00)) / 1_000_000.0;
            if (low.Contains("argon") || low.Contains("carbon"))
                return ((Math.Max(0, promptTokens) * 4.00) + (Math.Max(0, responseTokens) * 20.00)) / 1_000_000.0;
            if (low.Contains("haiku"))
                return ((Math.Max(0, promptTokens) * 0.80) + (Math.Max(0, responseTokens) * 4.00)) / 1_000_000.0;
            if (low.Contains("sonnet"))
                return ((Math.Max(0, promptTokens) * 3.00) + (Math.Max(0, responseTokens) * 15.00)) / 1_000_000.0;
            if (low.Contains("opus"))
                return ((Math.Max(0, promptTokens) * 15.00) + (Math.Max(0, responseTokens) * 75.00)) / 1_000_000.0;
            if (low.Contains("mini"))
                return ((Math.Max(0, promptTokens) * 0.40) + (Math.Max(0, responseTokens) * 1.60)) / 1_000_000.0;
            if (low.Contains("gpt-"))
                return ((Math.Max(0, promptTokens) * 2.00) + (Math.Max(0, responseTokens) * 8.00)) / 1_000_000.0;
            if (low.Contains("pro"))
                return ((Math.Max(0, promptTokens) * 1.25) + (Math.Max(0, responseTokens) * 10.00)) / 1_000_000.0;

            return ((Math.Max(0, promptTokens) * 1.00) + (Math.Max(0, responseTokens) * 4.00)) / 1_000_000.0;
        }

        public static ApiBudgetPolicy LoadPolicy(string? policyPath = null)
        {
            string path = string.IsNullOrWhiteSpace(policyPath) ? GetDefaultBudgetPolicyPath() : policyPath!;
            lock (IoLock)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        string raw = File.ReadAllText(path, Encoding.UTF8);
                        var parsed = JsonSerializer.Deserialize<ApiBudgetPolicy>(raw);
                        if (parsed != null)
                        {
                            parsed.Normalize();
                            return parsed;
                        }
                    }
                }
                catch { }
            }
            return new ApiBudgetPolicy();
        }

        public static ApiBudgetPolicy SavePolicy(ApiBudgetPolicy policy, string? policyPath = null)
        {
            var clean = policy ?? new ApiBudgetPolicy();
            clean.Normalize();
            string path = string.IsNullOrWhiteSpace(policyPath) ? GetDefaultBudgetPolicyPath() : policyPath!;
            lock (IoLock)
            {
                try
                {
                    string? dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrWhiteSpace(dir))
                        Directory.CreateDirectory(dir!);
                    File.WriteAllText(path, JsonSerializer.Serialize(clean, JsonOpts), Encoding.UTF8);
                }
                catch { }
            }
            return clean;
        }

        public static ApiUsageRecord RecordUsage(
            string provider,
            string modelId,
            int promptTokens,
            int responseTokens,
            long durationMs,
            string operation,
            string? customEndpointUrl = null,
            string? ledgerPath = null,
            DateTime? timestampUtc = null)
        {
            double cost = EstimateCostUsd(modelId, provider, promptTokens, responseTokens, customEndpointUrl);
            var rec = new ApiUsageRecord
            {
                TimestampUtc = (timestampUtc ?? DateTime.UtcNow).ToString("o", CultureInfo.InvariantCulture),
                Provider = (provider ?? string.Empty).Trim(),
                ModelId = (modelId ?? string.Empty).Trim(),
                PromptTokens = Math.Max(0, promptTokens),
                ResponseTokens = Math.Max(0, responseTokens),
                EstimatedCostUsd = Math.Round(cost, 8),
                DurationMs = Math.Max(0, durationMs),
                Operation = (operation ?? string.Empty).Trim()
            };

            string path = string.IsNullOrWhiteSpace(ledgerPath) ? GetDefaultLedgerPath() : ledgerPath!;
            lock (IoLock)
            {
                try
                {
                    string? dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrWhiteSpace(dir))
                        Directory.CreateDirectory(dir!);
                    File.AppendAllText(path, JsonSerializer.Serialize(rec) + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
            }
            return rec;
        }

        public static void ResetUsage(string? ledgerPath = null)
        {
            string path = string.IsNullOrWhiteSpace(ledgerPath) ? GetDefaultLedgerPath() : ledgerPath!;
            lock (IoLock)
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                }
                catch { }
            }
        }

        public static ApiBudgetStatus GetSummary(
            string? ledgerPath = null,
            string? policyPath = null,
            DateTime? utcNowOverride = null)
        {
            DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;
            DateTime todayLocal = nowUtc.ToLocalTime().Date;
            int curYear = todayLocal.Year;
            int curMonth = todayLocal.Month;

            ApiBudgetPolicy policy = LoadPolicy(policyPath);
            string path = string.IsNullOrWhiteSpace(ledgerPath) ? GetDefaultLedgerPath() : ledgerPath!;

            var status = new ApiBudgetStatus { Policy = policy };
            var byModel = new Dictionary<string, (int Reqs, long InTok, long OutTok, double Cost)>(StringComparer.OrdinalIgnoreCase);

            lock (IoLock)
            {
                if (File.Exists(path))
                {
                    try
                    {
                        foreach (string line in File.ReadLines(path, Encoding.UTF8))
                        {
                            if (string.IsNullOrWhiteSpace(line)) continue;
                            ApiUsageRecord? rec = null;
                            try { rec = JsonSerializer.Deserialize<ApiUsageRecord>(line); }
                            catch { continue; }
                            if (rec == null) continue;

                            status.TotalRequests++;
                            status.TotalCostUsd += rec.EstimatedCostUsd;

                            DateTime tsLocal = nowUtc.ToLocalTime();
                            if (!string.IsNullOrWhiteSpace(rec.TimestampUtc) &&
                                DateTime.TryParse(rec.TimestampUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsedUtc))
                            {
                                tsLocal = parsedUtc.ToLocalTime();
                            }

                            if (tsLocal.Year == curYear && tsLocal.Month == curMonth)
                            {
                                status.MonthRequests++;
                                status.MonthCostUsd += rec.EstimatedCostUsd;
                                status.MonthInputTokens += rec.PromptTokens;
                                status.MonthOutputTokens += rec.ResponseTokens;

                                string mKey = string.IsNullOrWhiteSpace(rec.ModelId) ? (rec.Provider ?? "unknown") : rec.ModelId;
                                var prev = byModel.TryGetValue(mKey, out var cur) ? cur : (0, 0L, 0L, 0.0);
                                byModel[mKey] = (prev.Item1 + 1, prev.Item2 + rec.PromptTokens, prev.Item3 + rec.ResponseTokens, prev.Item4 + rec.EstimatedCostUsd);
                            }

                            if (tsLocal.Date == todayLocal)
                            {
                                status.TodayRequests++;
                                status.TodayCostUsd += rec.EstimatedCostUsd;
                                status.TodayInputTokens += rec.PromptTokens;
                                status.TodayOutputTokens += rec.ResponseTokens;
                            }
                        }
                    }
                    catch { }
                }
            }

            status.ModelBreakdown = byModel
                .OrderByDescending(kv => kv.Value.Cost)
                .ThenByDescending(kv => kv.Value.Reqs)
                .Take(6)
                .Select(kv => new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                {
                    ["modelId"] = kv.Key,
                    ["requests"] = kv.Value.Reqs,
                    ["inputTokens"] = kv.Value.InTok,
                    ["outputTokens"] = kv.Value.OutTok,
                    ["costUsd"] = Math.Round(kv.Value.Cost, 6)
                })
                .ToList();

            EvaluatePolicy(status);
            return status;
        }

        public static void EnforceBudgetBeforeRequest(
            string provider,
            string? customEndpointUrl = null,
            string? ledgerPath = null,
            string? policyPath = null)
        {
            if (IsLocalZeroCostEndpoint(provider, customEndpointUrl)) return;

            ApiBudgetStatus summary = GetSummary(ledgerPath, policyPath);
            if (summary.IsBlocked)
            {
                throw new InvalidOperationException(summary.StatusMessage);
            }
        }

        private static void EvaluatePolicy(ApiBudgetStatus status)
        {
            ApiBudgetPolicy p = status.Policy;
            double warnRatio = Math.Max(0.5, Math.Min(1.0, p.WarnThresholdPercent / 100.0));

            bool dailyExceeded = p.DailyLimitUsd > 0 && status.TodayCostUsd >= p.DailyLimitUsd;
            bool monthlyExceeded = p.MonthlyLimitUsd > 0 && status.MonthCostUsd >= p.MonthlyLimitUsd;
            bool dailyWarn = p.DailyLimitUsd > 0 && status.TodayCostUsd >= (p.DailyLimitUsd * warnRatio);
            bool monthlyWarn = p.MonthlyLimitUsd > 0 && status.MonthCostUsd >= (p.MonthlyLimitUsd * warnRatio);

            if (dailyExceeded || monthlyExceeded)
            {
                string part = dailyExceeded
                    ? $"Daily BYOK spending limit reached (${status.TodayCostUsd:F4} / ${p.DailyLimitUsd:F2})"
                    : $"Monthly BYOK spending limit reached (${status.MonthCostUsd:F4} / ${p.MonthlyLimitUsd:F2})";

                if (p.BlockOnExceed)
                {
                    status.IsBlocked = true;
                    status.IsWarning = true;
                    status.StatusMessage = $"{part}. Requests are blocked by your Budget Controls — raise the limit or disable blocking in Settings → AI Engine.";
                }
                else
                {
                    status.IsWarning = true;
                    status.StatusMessage = $"{part} (warning only — blocking is disabled in Settings → AI Engine).";
                }
            }
            else if (dailyWarn || monthlyWarn)
            {
                status.IsWarning = true;
                if (dailyWarn)
                {
                    int pct = (int)Math.Round((status.TodayCostUsd / p.DailyLimitUsd) * 100.0);
                    status.StatusMessage = $"Approaching daily BYOK budget: ${status.TodayCostUsd:F4} / ${p.DailyLimitUsd:F2} ({pct}%).";
                }
                else
                {
                    int pct = (int)Math.Round((status.MonthCostUsd / p.MonthlyLimitUsd) * 100.0);
                    status.StatusMessage = $"Approaching monthly BYOK budget: ${status.MonthCostUsd:F4} / ${p.MonthlyLimitUsd:F2} ({pct}%).";
                }
            }
        }
    }
}
