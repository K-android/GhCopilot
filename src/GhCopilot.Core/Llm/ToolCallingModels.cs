using System;
using System.Collections.Generic;

namespace GhCopilot.Core.Llm
{
    public sealed class LlmToolDeclaration
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string ParametersSchemaJson { get; set; } = "{\"type\":\"object\",\"properties\":{}}";
        public bool CacheBreakpoint { get; set; }
    }

    public sealed class LlmToolCall
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string ArgumentsJson { get; set; } = "{}";
        public string? ThoughtSignature { get; set; }
    }

    public sealed class LlmToolResult
    {
        public string CallId { get; set; } = string.Empty;
        public string ToolName { get; set; } = string.Empty;
        public string ResultJson { get; set; } = "{}";
        public bool IsError { get; set; }
    }

    public sealed class LlmToolTurnMessage
    {
        public string Role { get; set; } = "user"; // "user" | "assistant" | "tool"
        public string Text { get; set; } = string.Empty;
        public string? ImageBase64 { get; set; }
        public string? ImageMimeType { get; set; }
        public List<LlmToolCall> ToolCalls { get; set; } = new List<LlmToolCall>();
        public List<LlmToolResult> ToolResults { get; set; } = new List<LlmToolResult>();
        public string? RawProviderPartsJson { get; set; }
    }

    public sealed class LlmToolTurnResult
    {
        public string Text { get; set; } = string.Empty;
        public List<LlmToolCall> ToolCalls { get; set; } = new List<LlmToolCall>();
        public string? RawProviderPartsJson { get; set; }
        public LlmUsage Usage { get; set; } = new LlmUsage();
        public string FallbackNotice { get; set; } = string.Empty;
        public bool HasToolCalls => ToolCalls != null && ToolCalls.Count > 0;
    }
}
