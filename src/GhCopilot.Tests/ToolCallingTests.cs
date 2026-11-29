using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core.Llm;
using Xunit;

namespace GhCopilot.Tests
{
    public sealed class ToolCallingTests
    {
        private sealed class CapturingHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;
            public readonly List<string> Bodies = new List<string>();

            public CapturingHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder)
                => _responder = responder;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
                Bodies.Add(body);
                return _responder(request, body);
            }

            public static HttpResponseMessage OkJson(string json)
                => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
        }

        [Fact]
        public async Task GenerateToolTurnAsync_Gemini_ParsesFunctionCallAndPreservesThoughtSignatureOnReplay()
        {
            int turn = 0;
            var handler = new CapturingHandler((req, body) =>
            {
                turn++;
                if (turn == 1)
                {
                    return CapturingHandler.OkJson(@"{
                      ""candidates"": [{
                        ""content"": {
                          ""parts"": [{
                            ""functionCall"": { ""name"": ""inspect_mesh_diagnostics"", ""args"": { ""elementIds"": [323404] } },
                            ""thoughtSignature"": ""sig_xyz_123""
                          }]
                        }
                      }],
                      ""usageMetadata"": { ""promptTokenCount"": 200, ""candidatesTokenCount"": 40 }
                    }");
                }
                return CapturingHandler.OkJson(@"{
                  ""candidates"": [{
                    ""content"": {
                      ""parts"": [{ ""text"": ""Mesh inspected cleanly."" }]
                    }
                  }],
                  ""usageMetadata"": { ""promptTokenCount"": 260, ""candidatesTokenCount"": 22 }
                }");
            });

            using var http = new HttpClient(handler);
            using var client = new LlmClient(http);

            var tools = new List<LlmToolDeclaration>
            {
                new LlmToolDeclaration
                {
                    Name = "inspect_mesh_diagnostics",
                    Description = "Inspect mesh diagnostics.",
                    ParametersSchemaJson = "{\"type\":\"object\",\"properties\":{\"elementIds\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"}}}}"
                }
            };

            var msgs = new List<LlmToolTurnMessage>
            {
                new LlmToolTurnMessage { Role = "user", Text = "Inspect cave mesh 323404" }
            };

            LlmToolTurnResult r1 = await client.GenerateToolTurnAsync("test-key", "gemini-2.5-flash", "sys", msgs, tools, provider: "Gemini");
            Assert.True(r1.HasToolCalls);
            Assert.Single(r1.ToolCalls);
            Assert.Equal("inspect_mesh_diagnostics", r1.ToolCalls[0].Name);
            Assert.Equal("sig_xyz_123", r1.ToolCalls[0].ThoughtSignature);
            Assert.Equal(200, r1.Usage.PromptTokens);
            Assert.Equal(40, r1.Usage.ResponseTokens);

            msgs.Add(new LlmToolTurnMessage
            {
                Role = "assistant",
                ToolCalls = r1.ToolCalls,
                RawProviderPartsJson = r1.RawProviderPartsJson
            });
            msgs.Add(new LlmToolTurnMessage
            {
                Role = "tool",
                ToolResults = new List<LlmToolResult>
                {
                    new LlmToolResult
                    {
                        CallId = r1.ToolCalls[0].Id,
                        ToolName = r1.ToolCalls[0].Name,
                        ResultJson = "{\"tris\":78110}"
                    }
                }
            });

            LlmToolTurnResult r2 = await client.GenerateToolTurnAsync("test-key", "gemini-2.5-flash", "sys", msgs, tools, provider: "Gemini");
            Assert.False(r2.HasToolCalls);
            Assert.Equal("Mesh inspected cleanly.", r2.Text);
            Assert.Contains("sig_xyz_123", handler.Bodies[1]);
            Assert.Contains("functionResponse", handler.Bodies[1]);
        }

        [Fact]
        public async Task GenerateToolTurnAsync_Anthropic_And_OpenAi_Roundtrip()
        {
            var anthropicHandler = new CapturingHandler((req, body) =>
            {
                Assert.Contains("input_schema", body);
                return CapturingHandler.OkJson(@"{
                  ""content"": [
                    { ""type"": ""text"", ""text"": ""Checking elements."" },
                    { ""type"": ""tool_use"", ""id"": ""toolu_01"", ""name"": ""query_elements"", ""input"": { ""category"": ""Walls"" } }
                  ],
                  ""usage"": { ""input_tokens"": 110, ""output_tokens"": 35 }
                }");
            });

            using (var httpA = new HttpClient(anthropicHandler))
            using (var clientA = new LlmClient(httpA))
            {
                var resA = await clientA.GenerateToolTurnAsync(
                    "anth-key",
                    "claude-sonnet-4",
                    "sys",
                    new[] { new LlmToolTurnMessage { Role = "user", Text = "List walls" } },
                    new[] { new LlmToolDeclaration { Name = "query_elements", Description = "Query" } },
                    provider: "Anthropic");
                Assert.True(resA.HasToolCalls);
                Assert.Equal("toolu_01", resA.ToolCalls[0].Id);
                Assert.Equal("query_elements", resA.ToolCalls[0].Name);
                Assert.Equal("Checking elements.", resA.Text);
            }

            var openAiHandler = new CapturingHandler((req, body) =>
            {
                Assert.Contains("\"type\":\"function\"", body);
                return CapturingHandler.OkJson(@"{
                  ""choices"": [{
                    ""message"": {
                      ""role"": ""assistant"",
                      ""content"": null,
                      ""tool_calls"": [{
                        ""id"": ""call_abc"",
                        ""type"": ""function"",
                        ""function"": { ""name"": ""create_walls"", ""arguments"": ""{\""height\"":\""3000mm\""}"" }
                      }]
                    }
                  }],
                  ""usage"": { ""prompt_tokens"": 90, ""completion_tokens"": 25 }
                }");
            });

            using (var httpO = new HttpClient(openAiHandler))
            using (var clientO = new LlmClient(httpO))
            {
                var resO = await clientO.GenerateToolTurnAsync(
                    "oai-key",
                    "gpt-4o",
                    "sys",
                    new[] { new LlmToolTurnMessage { Role = "user", Text = "Create wall" } },
                    new[] { new LlmToolDeclaration { Name = "create_walls", Description = "Walls" } },
                    provider: "OpenAI");
                Assert.True(resO.HasToolCalls);
                Assert.Equal("call_abc", resO.ToolCalls[0].Id);
                Assert.Equal("create_walls", resO.ToolCalls[0].Name);
            }
        }

        [Fact]
        public async Task GenerateToolTurnAsync_Gemini_IncludesInlineImageDataWhenAttached()
        {
            var handler = new CapturingHandler((req, body) =>
            {
                Assert.Contains("inlineData", body);
                Assert.Contains("image/png", body);
                Assert.Contains("QUJD", body);
                return CapturingHandler.OkJson(@"{
                  ""candidates"": [{
                    ""content"": { ""parts"": [{ ""text"": ""Inspected attached Rhino screenshot."" }] }
                  }],
                  ""usageMetadata"": { ""promptTokenCount"": 50, ""candidatesTokenCount"": 12 }
                }");
            });

            using var http = new HttpClient(handler);
            using var client = new LlmClient(http);
            var res = await client.GenerateToolTurnAsync(
                "gem-key",
                "gemini-2.5-flash",
                "sys",
                new[]
                {
                    new LlmToolTurnMessage
                    {
                        Role = "user",
                        Text = "Trim walls protruding past roof",
                        ImageBase64 = "QUJD",
                        ImageMimeType = "image/png"
                    }
                },
                new[] { new LlmToolDeclaration { Name = "inspect_rhino_scene", Description = "Inspect" } },
                provider: "Gemini");

            Assert.Equal("Inspected attached Rhino screenshot.", res.Text);
        }
    }
}
