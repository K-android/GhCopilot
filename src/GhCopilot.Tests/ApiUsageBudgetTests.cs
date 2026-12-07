using System;
using System.IO;
using GhCopilot.Core.Settings;
using Xunit;

namespace GhCopilot.Tests
{
    public sealed class ApiUsageBudgetTests
    {
        [Fact]
        public void EstimateCostUsd_CalculatesKnownModelsAndZeroForLocalEndpoints()
        {
            double hydrogenCost = ApiUsageBudgetStore.EstimateCostUsd("gemini-4-hydrogen", "Gemini", 1_000_000, 1_000_000);
            Assert.Equal(9.00, hydrogenCost, 4); // $1.50 in + $7.50 out

            double flashCost = ApiUsageBudgetStore.EstimateCostUsd("gemini-2.5-flash", "Gemini", 500_000, 200_000);
            Assert.Equal(0.65, flashCost, 4); // 0.15 + 0.50

            Assert.Equal(0.0, ApiUsageBudgetStore.EstimateCostUsd("llama3.2", "Ollama", 100_000, 50_000));
            Assert.Equal(0.0, ApiUsageBudgetStore.EstimateCostUsd("gemini-4-hydrogen", "OpenAI", 100_000, 50_000, "http://localhost:11434/v1"));
        }

        [Fact]
        public void RecordUsageAndSummary_AggregatesTodayMonthModelBreakdownAndResetsCleanly()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "ghcopilot-budget-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            string ledgerPath = Path.Combine(tmpDir, "usage.jsonl");
            string policyPath = Path.Combine(tmpDir, "budget.json");

            try
            {
                var fixedUtc = DateTime.UtcNow;
                ApiUsageBudgetStore.RecordUsage("Gemini", "gemini-4-hydrogen", 1_000_000, 100_000, 1200, "tool_turn", null, ledgerPath, fixedUtc);
                ApiUsageBudgetStore.RecordUsage("Gemini", "gemini-2.5-flash", 1_000_000, 0, 500, "text", null, ledgerPath, fixedUtc.AddDays(-2));

                ApiBudgetStatus status = ApiUsageBudgetStore.GetSummary(ledgerPath, policyPath, fixedUtc);
                Assert.Equal(2, status.TotalRequests);
                Assert.Equal(1, status.TodayRequests);
                Assert.Equal(1_000_000, status.TodayInputTokens);
                Assert.Equal(100_000, status.TodayOutputTokens);
                Assert.Equal(2.25, status.TodayCostUsd, 4); // $1.50 + $0.75

                Assert.Equal(2, status.MonthRequests);
                Assert.Equal(2.55, status.MonthCostUsd, 4); // $2.25 + $0.30
                Assert.Equal(2, status.ModelBreakdown.Count);

                ApiUsageBudgetStore.ResetUsage(ledgerPath);
                ApiBudgetStatus afterReset = ApiUsageBudgetStore.GetSummary(ledgerPath, policyPath, fixedUtc);
                Assert.Equal(0, afterReset.TotalRequests);
                Assert.Equal(0.0, afterReset.MonthCostUsd, 6);
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        [Fact]
        public void BudgetPolicy_WarnsAtThresholdAndBlocksOnlyWhenBlockOnExceedEnabled()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "ghcopilot-budget-pol-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            string ledgerPath = Path.Combine(tmpDir, "usage.jsonl");
            string policyPath = Path.Combine(tmpDir, "budget.json");

            try
            {
                var fixedUtc = DateTime.UtcNow;
                ApiUsageBudgetStore.SavePolicy(new ApiBudgetPolicy
                {
                    DailyLimitUsd = 2.00,
                    MonthlyLimitUsd = 20.00,
                    WarnThresholdPercent = 80,
                    BlockOnExceed = false
                }, policyPath);

                // $1.65 today >= 80% of $2.00 -> warning without block
                ApiUsageBudgetStore.RecordUsage("Gemini", "gemini-4-hydrogen", 1_100_000, 0, 400, "text", null, ledgerPath, fixedUtc);
                ApiBudgetStatus warnStatus = ApiUsageBudgetStore.GetSummary(ledgerPath, policyPath, fixedUtc);
                Assert.True(warnStatus.IsWarning);
                Assert.False(warnStatus.IsBlocked);
                Assert.Contains("Approaching daily BYOK budget", warnStatus.StatusMessage);

                // Exceed $2.00 with BlockOnExceed = false -> warning only, Enforce does not throw
                ApiUsageBudgetStore.RecordUsage("Gemini", "gemini-4-hydrogen", 400_000, 0, 400, "text", null, ledgerPath, fixedUtc);
                ApiBudgetStatus exceededWarnOnly = ApiUsageBudgetStore.GetSummary(ledgerPath, policyPath, fixedUtc);
                Assert.True(exceededWarnOnly.IsWarning);
                Assert.False(exceededWarnOnly.IsBlocked);
                ApiUsageBudgetStore.EnforceBudgetBeforeRequest("Gemini", null, ledgerPath, policyPath);

                // Turn on hard blocking -> Enforce throws InvalidOperationException, Ollama still allowed
                ApiUsageBudgetStore.SavePolicy(new ApiBudgetPolicy
                {
                    DailyLimitUsd = 2.00,
                    MonthlyLimitUsd = 20.00,
                    WarnThresholdPercent = 80,
                    BlockOnExceed = true
                }, policyPath);

                var ex = Assert.Throws<InvalidOperationException>(() =>
                    ApiUsageBudgetStore.EnforceBudgetBeforeRequest("Gemini", null, ledgerPath, policyPath));
                Assert.Contains("Daily BYOK spending limit reached", ex.Message);

                ApiUsageBudgetStore.EnforceBudgetBeforeRequest("Ollama", "http://localhost:11434/v1", ledgerPath, policyPath);
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        [Fact]
        public void PerModelEffort_PersistsSeparatelyAndControlsTokenBudgets()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "ghcopilot-effort-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            string settingsPath = Path.Combine(tmpDir, "settings.json");

            try
            {
                var settings = new AppSettings();
                settings.SetEffortForModel("gemini-4-hydrogen", "low");
                settings.SetEffortForModel("gemini-4-neon", "medium");
                settings.SetEffortForModel("gemini-4-carbon", "high");
                settings.Save(settingsPath);

                AppSettings reloaded = AppSettings.Load(settingsPath);
                Assert.Equal("low", reloaded.GetEffortForModel("gemini-4-hydrogen"));
                Assert.Equal("medium", reloaded.GetEffortForModel("gemini-4-neon"));
                Assert.Equal("high", reloaded.GetEffortForModel("gemini-4-carbon"));

                var lowProfile = GhCopilot.Core.Llm.LlmClient.ResolveEffortProfile("gemini-4-hydrogen", hasRecentError: false, explicitEffort: "low");
                var medProfile = GhCopilot.Core.Llm.LlmClient.ResolveEffortProfile("gemini-4-neon", hasRecentError: false, explicitEffort: "medium");
                var highProfile = GhCopilot.Core.Llm.LlmClient.ResolveEffortProfile("gemini-4-carbon", hasRecentError: false, explicitEffort: "high");

                Assert.Equal(0, lowProfile.GeminiThinkingBudget);
                Assert.Equal(2048, lowProfile.ToolMaxOutputTokens);
                Assert.True(medProfile.GeminiThinkingBudget > lowProfile.GeminiThinkingBudget);
                Assert.Equal(4096, medProfile.ToolMaxOutputTokens);
                Assert.Equal(4096, highProfile.GeminiThinkingBudget);
                Assert.Equal(8192, highProfile.ToolMaxOutputTokens);
                Assert.Equal("low", lowProfile.OpenAiReasoningEffort);
                Assert.Equal("high", highProfile.OpenAiReasoningEffort);
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }
    }
}
