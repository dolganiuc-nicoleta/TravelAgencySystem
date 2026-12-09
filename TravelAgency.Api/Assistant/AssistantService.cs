using System.Security.Claims;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.Caching.Memory;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TravelAgency.Api.Auth;

namespace TravelAgency.Api.Assistant;

/// <summary>
/// In-app travel assistant. Claude gets the agency's MCP tools (listed and called as the signed-in user,
/// so the MCP server's role checks apply), and this class runs the tool-use loop.
/// Conversations live server-side, keyed by user, so a client cannot inject a fake history.
/// </summary>
public sealed class AssistantService
{
    public const int MaxMessageLength = 2000;
    private const string Model = "claude-opus-5-5";
    private const int MaxToolRounds = 8;
    private const int MaxHistoryMessages = 60;
    private static readonly TimeSpan ConversationIdle = TimeSpan.FromHours(1);

    private readonly AnthropicClient? _claude;
    private readonly Uri _mcpEndpoint;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AssistantService> _logger;

    public AssistantService(IConfiguration config, IMemoryCache cache, ILogger<AssistantService> logger)
    {
        _cache = cache;
        _logger = logger;
        _mcpEndpoint = new Uri(config["Assistant:McpEndpoint"] ?? "http://localhost:5280/mcp");

        var apiKey = config["Anthropic:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
            apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (!string.IsNullOrWhiteSpace(apiKey))
            _claude = new AnthropicClient { ApiKey = apiKey };
    }

    public bool IsConfigured => _claude != null;

    public async Task<AssistantReply> ChatAsync(
        ClaimsPrincipal user, string bearerToken, string? conversationId, string message, CancellationToken ct)
    {
        if (_claude == null)
            throw new AssistantUnavailableException("The AI assistant is not configured on the server (missing Anthropic API key).");

        var userId = user.GetUserId();
        var conversation = LoadOrStart(userId, conversationId);
        var gate = conversation.Gate;
        await gate.WaitAsync(ct);
        try
        {
            if (conversation.Messages.Count >= MaxHistoryMessages)
                throw new AssistantInputException("This conversation is too long. Start a new conversation.");

            // Work on a copy; the conversation is only updated when the whole turn succeeds.
            var messages = new List<BetaMessageParam>(conversation.Messages)
            {
                new BetaUserMessageParam { Content = message }
            };

            await using var mcp = await ConnectMcpAsync(bearerToken, ct);
            var mcpTools = await mcp.ListToolsAsync(cancellationToken: ct);
            var tools = mcpTools.Select(ToClaudeTool).ToList();
            var system = SystemPrompt(user.GetRole(), user.GetUsername());
            var toolsUsed = new List<string>();

            for (var round = 0; round < MaxToolRounds; round++)
            {
                var response = await _claude.Beta.Messages.Create(new MessageCreateParams
                {
                    Model = Model,
                    MaxTokens = 16000,
                    System = system,
                    Tools = tools,
                    Messages = messages,
                    OutputConfig = new BetaOutputConfig { Effort = Effort.Medium },
                    // If a safety classifier declines, let the API retry on its recommended fallback model.
                    Betas = ["server-side-fallback-2026-07-01"],
                    Fallbacks = new Default(),
                }, ct);

                var stop = response.StopReason?.Raw();
                if (stop == "refusal")
                    return new AssistantReply(conversation.Id, "Sorry, I can't help with that request.", toolsUsed);

                // Echo the assistant turn unchanged (thinking blocks included) so the history stays valid.
                messages.Add(new BetaAssistantMessageParam
                {
                    Content = response.Content.Select(b => new BetaContentBlockParam(b.Json)).ToList()
                });

                var toolUses = response.Content
                    .Select(b => b.TryPickToolUse(out var tu) ? tu : null)
                    .OfType<BetaToolUseBlock>()
                    .ToList();

                if (stop == "max_tokens" && toolUses.Count > 0)
                    throw new InvalidOperationException("The assistant's tool call was cut off (max_tokens).");

                if (stop != "tool_use" || toolUses.Count == 0)
                {
                    var text = string.Join("\n\n", response.Content
                        .Select(b => b.TryPickText(out var t) ? t.Text : null)
                        .Where(t => !string.IsNullOrWhiteSpace(t)));
                    Commit(conversation, messages);
                    return new AssistantReply(conversation.Id, text.Trim(), toolsUsed);
                }

                // Run every requested tool and return all results in one user message.
                var results = new List<BetaContentBlockParam>();
                foreach (var toolUse in toolUses)
                {
                    toolsUsed.Add(toolUse.Name);
                    var (content, isError) = await CallToolAsync(mcp, toolUse, ct);
                    results.Add(new BetaToolResultBlockParam { ToolUseID = toolUse.ID, Content = content, IsError = isError });
                }
                messages.Add(new BetaUserMessageParam { Content = results });
            }

            throw new InvalidOperationException("The assistant did not finish within the tool-call limit.");
        }
        finally
        {
            gate.Release();
        }
    }

    public void EndConversation(ClaimsPrincipal user, string conversationId) =>
        _cache.Remove(CacheKey(user.GetUserId(), conversationId));

    private async Task<McpClient> ConnectMcpAsync(string bearerToken, CancellationToken ct)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = _mcpEndpoint,
            Name = "TravelAgency.Assistant",
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + bearerToken }
        });
        return await McpClient.CreateAsync(transport, cancellationToken: ct);
    }

    private async Task<(string Content, bool IsError)> CallToolAsync(McpClient mcp, BetaToolUseBlock toolUse, CancellationToken ct)
    {
        try
        {
            var args = toolUse.Input.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
            var result = await mcp.CallToolAsync(toolUse.Name, args, cancellationToken: ct);
            var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
            return (text.Length > 0 ? text : "(no content)", result.IsError == true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "MCP tool {Tool} failed", toolUse.Name);
            return ($"Tool '{toolUse.Name}' failed: {ex.Message}", true);
        }
    }

    /// <summary>Turns an MCP tool definition into a Claude tool definition (same name, description and JSON schema).</summary>
    private static BetaToolUnion ToClaudeTool(McpClientTool tool)
    {
        var schema = tool.JsonSchema;
        var properties = schema.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object
            ? p.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.Clone())
            : new Dictionary<string, JsonElement>();
        var required = schema.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Select(x => x.GetString()!).ToList()
            : new List<string>();

        return new BetaTool
        {
            Name = tool.Name,
            Description = tool.Description,
            InputSchema = new InputSchema { Properties = properties, Required = required }
        };
    }

    private static string SystemPrompt(string role, string username)
    {
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var common =
            $"You are the assistant built into the Travel Agency desktop app. Today is {today}. " +
            $"You are talking to {username}. Reply in the language the user writes in (most users write Romanian or English). " +
            "Keep answers short and practical. The app shows your reply as plain text, so write plain text only: " +
            "no markdown at all (no **bold**, no # headings, no tables); simple lines starting with \"- \" are fine. " +
            "When you report how many items there are, use the counts the tools return instead of counting yourself. " +
            "Only state facts about packages, prices, seats and bookings that come from your tools; never invent them. " +
            "Prices are in EUR. If a tool returns an error or nothing matches, say so and suggest how to widen the search. ";

        return role == "Agent"
            ? common +
              "The user is a travel agent. Help them find bookings and packages quickly and spot what needs attention " +
              "(pending requests, nearly sold-out packages, drafts). You can read data but not change it yet: to approve or " +
              "reject a booking, tell the agent to use the Bookings screen."
            : common +
              "The user is a client. Help them pick a trip from the agency's catalog: ask about budget, dates and preferences " +
              "when they are unclear, then recommend matching packages with their id, price and season. " +
              "You cannot book or pay yet: when they decide, tell them to open the package in the Packages screen and send a booking request. " +
              "You can show them their own bookings and explain each status.";
    }

    private Conversation LoadOrStart(int userId, string? conversationId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId) &&
            _cache.TryGetValue(CacheKey(userId, conversationId), out Conversation? existing) && existing != null)
            return existing;

        var created = new Conversation(Guid.NewGuid().ToString("N"), userId);
        Store(created);
        return created;
    }

    private void Commit(Conversation conversation, List<BetaMessageParam> messages)
    {
        conversation.Messages = messages;
        Store(conversation);
    }

    private void Store(Conversation c)
    {
        _cache.Set(CacheKey(c.UserId, c.Id), c, new MemoryCacheEntryOptions { SlidingExpiration = ConversationIdle });
    }

    // The user id is part of the key, so one user can never continue another user's conversation.
    private static string CacheKey(int userId, string conversationId) => $"assistant:{userId}:{conversationId}";

    private sealed class Conversation(string id, int userId)
    {
        public string Id { get; } = id;
        public int UserId { get; } = userId;
        public List<BetaMessageParam> Messages { get; set; } = [];
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }
}

public sealed record AssistantReply(string ConversationId, string Reply, IReadOnlyList<string> ToolsUsed);

public sealed class AssistantUnavailableException(string message) : Exception(message);

public sealed class AssistantInputException(string message) : Exception(message);
