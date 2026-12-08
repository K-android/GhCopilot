using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GhCopilot.Core.Llm
{
    public sealed class LlmDiagnosticEvent
    {
        public string TimestampUtc { get; set; } = DateTime.UtcNow.ToString("o");
        public string Provider { get; set; } = string.Empty;
        public string ModelId { get; set; } = string.Empty;
        public string FallbackModelId { get; set; } = string.Empty;
        public int? HttpStatus { get; set; }
        public string ReasonPhrase { get; set; } = string.Empty;
        public int Attempt { get; set; }
        public double? RetryAfterSeconds { get; set; }
        public string Outcome { get; set; } = string.Empty; // retrying | fallback_succeeded | failed | non_transient
        public string RawMessage { get; set; } = string.Empty;

        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
        {
            ["timestampUtc"] = TimestampUtc ?? string.Empty,
            ["provider"] = Provider ?? string.Empty,
            ["modelId"] = ModelId ?? string.Empty,
            ["fallbackModelId"] = FallbackModelId ?? string.Empty,
            ["httpStatus"] = HttpStatus.HasValue ? (object)HttpStatus.Value : 0,
            ["reasonPhrase"] = ReasonPhrase ?? string.Empty,
            ["attempt"] = Attempt,
            ["retryAfterSeconds"] = RetryAfterSeconds.HasValue ? (object)Math.Round(RetryAfterSeconds.Value, 1) : 0.0,
            ["outcome"] = Outcome ?? string.Empty,
            ["rawMessage"] = RawMessage ?? string.Empty
        };
    }

    /// <summary>
    /// Transient HTTP retry policy, Retry-After / "retry in N seconds" hint parser,
    /// exponential backoff with jitter (1s -> 2s -> 4s -> 8s), and same-provider fallback model resolver.
    /// </summary>
    public static class LlmRetryPolicy
    {
        public const int DefaultMaxRetries = 4;
        public const double MaxWaitSeconds = 30.0;

        private static readonly Regex RetryInSecRegex = new Regex(
            @"(?:retry\s+(?:in|after)|try\s+again\s+in)\s+(?<sec>\d+(?:\.\d+)?)\s*(?:s|sec|secs|second|seconds)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RetryDelayJsonRegex = new Regex(
            @"""retryDelay""\s*:\s*""(?<sec>\d+(?:\.\d+)?)s""",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly string[] HardQuotaMarkers =
        {
            "insufficient_quota",
            "billing_hard_limit",
            "credit balance is too low",
            "billing account",
            "check your plan and billing",
            "account is not active",
            "payment required"
        };

        /// <summary>
        /// Retries only transient status codes (408, 429, 5xx). Never retries 400, 401, 402, 403, 404, 422,
        /// or hard billing/credit exhaustion responses.
        /// </summary>
        public static bool IsRetryableStatus(int statusCode, string? responseBody)
        {
            if (statusCode == 400 || statusCode == 401 || statusCode == 402 || statusCode == 403 || statusCode == 404 || statusCode == 422)
                return false;

            if (statusCode == 408 || statusCode >= 500)
                return true;

            if (statusCode == 429)
            {
                if (!string.IsNullOrWhiteSpace(responseBody))
                {
                    string lower = responseBody!.ToLowerInvariant();
                    foreach (string marker in HardQuotaMarkers)
                    {
                        if (lower.Contains(marker))
                            return false;
                    }
                }
                return true;
            }

            return false;
        }

        public static bool TryParseRetryAfterSeconds(HttpResponseMessage? response, string? body, out double seconds)
        {
            seconds = 0;
            try
            {
                if (response?.Headers?.RetryAfter != null)
                {
                    if (response.Headers.RetryAfter.Delta.HasValue)
                    {
                        double delta = response.Headers.RetryAfter.Delta.Value.TotalSeconds;
                        if (delta > 0)
                        {
                            seconds = ClampWait(delta);
                            return true;
                        }
                    }
                    else if (response.Headers.RetryAfter.Date.HasValue)
                    {
                        double delta = (response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow).TotalSeconds;
                        if (delta > 0)
                        {
                            seconds = ClampWait(delta);
                            return true;
                        }
                    }
                }
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(body))
            {
                Match m = RetryInSecRegex.Match(body!);
                if (m.Success && double.TryParse(m.Groups["sec"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && parsed > 0)
                {
                    seconds = ClampWait(parsed);
                    return true;
                }

                Match jd = RetryDelayJsonRegex.Match(body!);
                if (jd.Success && double.TryParse(jd.Groups["sec"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedJson) && parsedJson > 0)
                {
                    seconds = ClampWait(parsedJson);
                    return true;
                }
            }

            return false;
        }

        public static int ComputeBackoffDelayMs(int attemptIndex, double? retryAfterSeconds = null, Random? rng = null)
        {
            rng ??= new Random();
            if (retryAfterSeconds.HasValue && retryAfterSeconds.Value > 0)
            {
                double hintSec = ClampWait(retryAfterSeconds.Value);
                int jitterMs = rng.Next(100, 450);
                return (int)Math.Round(hintSec * 1000.0) + jitterMs;
            }

            int clampedAttempt = Math.Max(0, Math.Min(5, attemptIndex));
            double baseMs = 1000.0 * (1 << clampedAttempt); // 1s, 2s, 4s, 8s, 16s
            double jitterFactor = 0.80 + (rng.NextDouble() * 0.40); // +/-20% jitter
            double totalMs = Math.Min(MaxWaitSeconds * 1000.0, baseMs * jitterFactor);
            return Math.Max(250, (int)Math.Round(totalMs));
        }

        /// <summary>
        /// Ordered 1-step-lower same-provider fallback ladder when the active model hits high demand (429/503/5xx),
        /// e.g. gemini-4-carbon -> gemini-4-argon -> gemini-4-neon -> gemini-4-hydrogen -> gemini-3.8-flash -> gemini-3.5-flash-lite.
        /// Keeps running on the user's primary key before ever touching a secondary key.
        /// </summary>
        public static IReadOnlyList<string> ResolveSameKeyStepDownChain(string? provider, string? modelId)
        {
            string p = (provider ?? "Gemini").Trim();
            string m = (modelId ?? string.Empty).Trim();
            string lower = m.ToLowerInvariant();

            if (string.Equals(p, "Gemini", StringComparison.OrdinalIgnoreCase))
            {
                if (lower.Contains("gemini-4-carbon"))
                    return new[] { "gemini-4-argon", "gemini-4-neon", "gemini-4-hydrogen" };
                if (lower.Contains("gemini-4-argon"))
                    return new[] { "gemini-4-neon", "gemini-4-hydrogen", "gemini-3.8-flash" };
                if (lower.Contains("gemini-4-neon"))
                    return new[] { "gemini-4-hydrogen", "gemini-3.8-flash" };
                if (lower.Contains("gemini-4-hydrogen"))
                    return new[] { "gemini-3.8-flash", "gemini-3.5-flash-lite" };
                if (lower.Contains("3.1-pro"))
                    return new[] { "gemini-3.8-flash", "gemini-3.5-flash-lite" };
                if (lower.Contains("3.8-flash"))
                    return new[] { "gemini-3.5-flash-lite", "gemini-2.5-flash" };
                if (lower.Contains("2.5-pro"))
                    return new[] { "gemini-2.5-flash", "gemini-3.5-flash-lite" };
                if (lower.Contains("pro") || lower.Contains("ultra"))
                    return new[] { "gemini-3.8-flash", "gemini-2.5-flash" };
                if (lower.Contains("2.5-flash") && !lower.Contains("lite"))
                    return new[] { "gemini-3.5-flash-lite" };
                return Array.Empty<string>();
            }

            if (string.Equals(p, "Anthropic", StringComparison.OrdinalIgnoreCase))
            {
                if (lower.Contains("haiku"))
                    return Array.Empty<string>();
                if (lower.Contains("opus"))
                    return new[] { "claude-sonnet-4-5", "claude-haiku-4-5-20251001" };
                if (lower.Contains("4-") || lower.Contains("-4"))
                    return new[] { "claude-haiku-4-5-20251001" };
                return new[] { "claude-3-5-haiku-latest" };
            }

            if (string.Equals(p, "OpenAI", StringComparison.OrdinalIgnoreCase))
            {
                if (lower.Contains("mini") || lower.Contains("nano"))
                    return Array.Empty<string>();
                if (lower.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase))
                    return new[] { "gpt-5-mini", "gpt-4.1-mini" };
                if (lower.StartsWith("gpt-4.1", StringComparison.OrdinalIgnoreCase))
                    return new[] { "gpt-4.1-mini" };
                return new[] { "gpt-4o-mini" };
            }

            return Array.Empty<string>();
        }

        /// <summary>
        /// Resolves the immediate 1-step-lower same-provider fallback model when the primary model is overloaded (429/503/5xx).
        /// </summary>
        public static string ResolveFallbackModel(string? provider, string? modelId)
        {
            IReadOnlyList<string> chain = ResolveSameKeyStepDownChain(provider, modelId);
            return chain.Count > 0 ? chain[0] : string.Empty;
        }

        /// <summary>
        /// Secondary Backup Key should ONLY run when the primary key completely fails
        /// (exhausted capacity across step-down models, 401/403 auth, 402 billing, or hard 429 quota),
        /// never for malformed 400/404/422 payload errors.
        /// </summary>
        public static bool ShouldTrySecondaryKey(LlmApiException? ex)
        {
            if (ex == null) return false;
            if (ex.IsTransient) return true;
            if (!ex.StatusCode.HasValue) return false;
            int code = (int)ex.StatusCode.Value;
            return code == 401 || code == 402 || code == 403 || code == 429;
        }

        private static double ClampWait(double sec) => Math.Max(0.5, Math.Min(MaxWaitSeconds, sec));
    }

    /// <summary>
    /// Cross-process shared concurrency gate so Archie (Revit), Mantis (Rhino), and Desktop Bridge
    /// share a single bounded request queue and cannot burst past per-minute API limits.
    /// </summary>
    public static class LlmSharedConcurrencyGate
    {
        public const int MaxConcurrentRequests = 2;
        private const string NamedSemaphoreId = @"Local\BIMCommandCenter_LlmQueue_v1";

        private static readonly SemaphoreSlim LocalGate = new SemaphoreSlim(MaxConcurrentRequests, MaxConcurrentRequests);
        private static readonly Semaphore? CrossProcessSemaphore = TryCreateNamedSemaphore();
        private static readonly object PaceLock = new object();
        private static DateTime _lastReleaseUtc = DateTime.MinValue;

        private static Semaphore? TryCreateNamedSemaphore()
        {
            try
            {
                return new Semaphore(MaxConcurrentRequests, MaxConcurrentRequests, NamedSemaphoreId);
            }
            catch
            {
                return null;
            }
        }

        public static async Task<IDisposable> AcquireAsync(CancellationToken ct, int minSpacingMs = 180)
        {
            await LocalGate.WaitAsync(ct).ConfigureAwait(false);
            bool acquiredNamed = false;
            try
            {
                if (CrossProcessSemaphore != null)
                {
                    acquiredNamed = await Task.Run(() =>
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            try
                            {
                                if (CrossProcessSemaphore.WaitOne(250))
                                    return true;
                            }
                            catch (AbandonedMutexException)
                            {
                                return true;
                            }
                            catch
                            {
                                return false;
                            }
                        }
                        ct.ThrowIfCancellationRequested();
                        return false;
                    }, ct).ConfigureAwait(false);
                }

                int waitPaceMs = 0;
                lock (PaceLock)
                {
                    double elapsedMs = (DateTime.UtcNow - _lastReleaseUtc).TotalMilliseconds;
                    if (elapsedMs >= 0 && elapsedMs < minSpacingMs)
                        waitPaceMs = (int)Math.Ceiling(minSpacingMs - elapsedMs);
                    _lastReleaseUtc = DateTime.UtcNow.AddMilliseconds(waitPaceMs);
                }
                if (waitPaceMs > 0)
                    await Task.Delay(waitPaceMs, ct).ConfigureAwait(false);

                return new Lease(acquiredNamed);
            }
            catch
            {
                if (acquiredNamed && CrossProcessSemaphore != null)
                {
                    try { CrossProcessSemaphore.Release(); } catch { }
                }
                LocalGate.Release();
                throw;
            }
        }

        private sealed class Lease : IDisposable
        {
            private readonly bool _releaseNamed;
            private int _disposed;

            public Lease(bool releaseNamed) => _releaseNamed = releaseNamed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                if (_releaseNamed && CrossProcessSemaphore != null)
                {
                    try { CrossProcessSemaphore.Release(); } catch { }
                }
                try { LocalGate.Release(); } catch { }
            }
        }
    }

    /// <summary>
    /// Shared cross-process ring buffer of recent LLM HTTP errors, retries, and model fallbacks
    /// surfaced in /doctor and the Agent Tasks monitor.
    /// </summary>
    public static class LlmDiagnosticsLog
    {
        private const int MaxEntries = 20;
        private static readonly object FileLock = new object();

        public static string LogFilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIMCommandCenter", "llm_diagnostics.json");

        public static void Record(LlmDiagnosticEvent ev)
        {
            if (ev == null) return;
            lock (FileLock)
            {
                try
                {
                    string path = LogFilePath;
                    string? dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir!);

                    List<LlmDiagnosticEvent> list = ReadUnsafe(path);
                    list.Add(ev);
                    if (list.Count > MaxEntries)
                        list = list.Skip(list.Count - MaxEntries).ToList();

                    string json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true });
                    string tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
                    File.WriteAllText(tmp, json);
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                }
                catch { }
            }
        }

        public static List<LlmDiagnosticEvent> ReadRecent(int maxCount = 10)
        {
            lock (FileLock)
            {
                List<LlmDiagnosticEvent> all = ReadUnsafe(LogFilePath);
                if (all.Count == 0) return all;
                int take = Math.Max(1, Math.Min(MaxEntries, maxCount));
                return all.Skip(Math.Max(0, all.Count - take)).Reverse().ToList();
            }
        }

        private static List<LlmDiagnosticEvent> ReadUnsafe(string path)
        {
            try
            {
                if (!File.Exists(path)) return new List<LlmDiagnosticEvent>();
                string raw = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(raw)) return new List<LlmDiagnosticEvent>();
                return JsonSerializer.Deserialize<List<LlmDiagnosticEvent>>(raw) ?? new List<LlmDiagnosticEvent>();
            }
            catch
            {
                return new List<LlmDiagnosticEvent>();
            }
        }
    }
}
