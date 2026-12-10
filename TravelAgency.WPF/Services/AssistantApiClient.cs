using System;
using System.Collections.Generic;
using System.Configuration;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TravelAgency.WPF.Services
{
    /// <summary>
    /// Talks to the API's AI assistant. Signs in to the API with the user's credentials at login (the desktop app
    /// itself authenticates against the database), keeps the bearer token in memory only, and tracks the
    /// current conversation id.
    /// </summary>
    public sealed class AssistantApiClient : IDisposable
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private readonly HttpClient _http;
        private Task<bool>? _signIn;
        private string? _token;
        private string? _conversationId;

        public AssistantApiClient()
        {
            var baseUrl = ConfigurationManager.AppSettings["Api.BaseUrl"];
            if (string.IsNullOrWhiteSpace(baseUrl))
                baseUrl = "http://localhost:5280";

            // Claude may call several tools before answering, so allow more time than a normal API call.
            _http = new HttpClient { BaseAddress = new Uri(baseUrl.Trim().TrimEnd('/') + "/"), Timeout = TimeSpan.FromMinutes(3) };
        }

        public string Role { get; private set; } = "";

        /// <summary>Starts the API sign-in in the background; the login screen does not wait for it.</summary>
        public void BeginSignIn(string email, string password)
        {
            SignOut();
            _signIn = SignInAsync(email, password);
        }

        public void SignOut()
        {
            _signIn = null;
            _token = null;
            _conversationId = null;
            Role = "";
        }

        public async Task<AssistantResult> SendAsync(string message, CancellationToken ct = default)
        {
            if (_signIn == null || !await _signIn.ConfigureAwait(false) || _token == null)
                return AssistantResult.Fail(
                    "The assistant could not connect to the server. Make sure TravelAgency.Api is running, then sign out and sign in again.");

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "api/assistant/chat")
                {
                    Content = JsonContent.Create(new { conversationId = _conversationId, message }, options: Json)
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var reply = await response.Content.ReadFromJsonAsync<ChatReply>(Json, ct).ConfigureAwait(false);
                    _conversationId = reply?.ConversationId;
                    return AssistantResult.Ok(reply?.Reply ?? "", reply?.ToolsUsed ?? [], reply?.Actions ?? []);
                }

                return AssistantResult.Fail(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "Your assistant session has expired. Sign out and sign in again.",
                    HttpStatusCode.Forbidden => "The assistant is not available for this account.",
                    HttpStatusCode.TooManyRequests => "Too many messages in a short time. Wait a minute and try again.",
                    _ => await ReadErrorAsync(response, ct).ConfigureAwait(false)
                });
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return AssistantResult.Fail("The assistant took too long to answer. Please try again.");
            }
            catch (HttpRequestException)
            {
                return AssistantResult.Fail("Could not reach TravelAgency.Api. Make sure the API is running.");
            }
        }

        /// <summary>Forgets the current conversation (also on the server) so the next message starts fresh.</summary>
        public async Task StartNewConversationAsync()
        {
            var id = _conversationId;
            _conversationId = null;
            if (id == null || _token == null)
                return;

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, "api/assistant/conversations/" + Uri.EscapeDataString(id));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                using var _ = await _http.SendAsync(request).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                // The server forgets idle conversations on its own.
            }
        }

        /// <summary>The API token once sign-in has finished; null if the API could not be reached.</summary>
        public async Task<string?> GetTokenAsync()
        {
            var signIn = _signIn;
            if (signIn == null || !await signIn.ConfigureAwait(false))
                return null;
            return _token;
        }

        public Uri BaseAddress => _http.BaseAddress!;

        /// <summary>Tells the API about a booking change the desktop app wrote to the database, so others hear about it live.</summary>
        public async Task AnnounceBookingChangeAsync(int bookingId, string oldStatus)
        {
            var token = await GetTokenAsync().ConfigureAwait(false);
            if (token == null)
                return;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"api/bookings/{bookingId}/announce")
                {
                    Content = JsonContent.Create(new { oldStatus }, options: Json)
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var _ = await _http.SendAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Live updates are a convenience; the change itself is already saved.
            }
        }

        /// <summary>Agent: cancels a paid booking and refunds the client through Stripe (done by the API).</summary>
        public async Task<ActionOutcome> RefundBookingAsync(int bookingId)
        {
            var token = await GetTokenAsync().ConfigureAwait(false);
            if (token == null)
                return new ActionOutcome(false,
                    "Refunds need TravelAgency.Api. Make sure it is running, then sign out and sign in again. Nothing was changed.");
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"api/payments/bookings/{bookingId}/refund");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await _http.SendAsync(request).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadFromJsonAsync<ConfirmReply>(Json).ConfigureAwait(false);
                    return new ActionOutcome(true, body?.Message ?? "Booking cancelled and refunded.");
                }
                return new ActionOutcome(false, response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "Your session has expired. Sign out and sign in again.",
                    HttpStatusCode.Forbidden => "Only agents can refund bookings.",
                    _ => await ReadErrorAsync(response, CancellationToken.None).ConfigureAwait(false)
                });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                return new ActionOutcome(false, "Could not reach TravelAgency.Api. Nothing was changed.");
            }
        }

        /// <summary>Opens a Stripe Checkout for a confirmed booking; returns the payment page URL.</summary>
        public async Task<PaymentStart> StartPaymentAsync(int bookingId)
        {
            if (_signIn == null || !await _signIn.ConfigureAwait(false) || _token == null)
                return new PaymentStart(false, null,
                    "Online payment needs TravelAgency.Api. Make sure it is running, then sign out and sign in again.");

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"api/payments/bookings/{bookingId}/checkout");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                using var response = await _http.SendAsync(request).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadFromJsonAsync<CheckoutReply>(Json).ConfigureAwait(false);
                    return body?.CheckoutUrl is { Length: > 0 } url
                        ? new PaymentStart(true, url, "")
                        : new PaymentStart(false, null, "The payment page could not be opened.");
                }
                return new PaymentStart(false, null, response.StatusCode == HttpStatusCode.Unauthorized
                    ? "Your session has expired. Sign out and sign in again."
                    : await ReadErrorAsync(response, CancellationToken.None).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                return new PaymentStart(false, null, "Could not reach TravelAgency.Api. Nothing was charged.");
            }
        }

        /// <summary>Asks the server (which asks Stripe) whether the booking is paid. Null when it cannot tell.</summary>
        public async Task<string?> RefreshPaymentAsync(int bookingId, CancellationToken ct = default)
        {
            if (_token == null)
                return null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"api/payments/bookings/{bookingId}/refresh");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return null;
                var body = await response.Content.ReadFromJsonAsync<RefreshReply>(Json, ct).ConfigureAwait(false);
                return body?.PaymentStatus;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                return null;
            }
        }

        /// <summary>Carries out an action the assistant prepared. This request is the user's confirmation.</summary>
        public async Task<ActionOutcome> ConfirmActionAsync(string actionId)
        {
            if (_token == null)
                return new ActionOutcome(false, "Your assistant session has ended. Sign out and sign in again.");

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"api/assistant/actions/{Uri.EscapeDataString(actionId)}/confirm");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                using var response = await _http.SendAsync(request).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadFromJsonAsync<ConfirmReply>(Json).ConfigureAwait(false);
                    return new ActionOutcome(true, body?.Message ?? "Done.", body?.CheckoutUrl);
                }
                return new ActionOutcome(false, response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "Your assistant session has expired. Sign out and sign in again.",
                    HttpStatusCode.TooManyRequests => "Too many requests in a short time. Wait a minute and try again.",
                    _ => await ReadErrorAsync(response, CancellationToken.None).ConfigureAwait(false)
                });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                return new ActionOutcome(false, "Could not reach TravelAgency.Api. Nothing was changed.");
            }
        }

        /// <summary>Throws away an action the user does not want; it can no longer be confirmed.</summary>
        public async Task DismissActionAsync(string actionId)
        {
            if (_token == null)
                return;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, "api/assistant/actions/" + Uri.EscapeDataString(actionId));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                using var _ = await _http.SendAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // It expires on the server after a few minutes anyway.
            }
        }

        private async Task<bool> SignInAsync(string email, string password)
        {
            try
            {
                using var response = await _http.PostAsJsonAsync("api/auth/token", new { email, password }, Json).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return false;

                var body = await response.Content.ReadFromJsonAsync<TokenReply>(Json).ConfigureAwait(false);
                _token = body?.Token;
                Role = body?.Role ?? "";
                return _token != null;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                return false;
            }
        }

        private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
        {
            try
            {
                var error = await response.Content.ReadFromJsonAsync<ErrorReply>(Json, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(error?.Error))
                    return error.Error;
            }
            catch (JsonException)
            {
                // fall through
            }
            return $"The assistant failed ({(int)response.StatusCode}). Please try again.";
        }

        public void Dispose() => _http.Dispose();

        private sealed record TokenReply(string Token, string Role);
        private sealed record ChatReply(string ConversationId, string Reply, List<string> ToolsUsed, List<ProposedAction>? Actions);
        private sealed record ConfirmReply(string? Message, string? CheckoutUrl);
        private sealed record CheckoutReply(string? CheckoutUrl);
        private sealed record RefreshReply(string? PaymentStatus);
        private sealed record ErrorReply(string? Error);
    }

    public sealed record AssistantResult(
        bool Success, string Text, IReadOnlyList<string> ToolsUsed, IReadOnlyList<ProposedAction> Actions)
    {
        public static AssistantResult Ok(string text, IReadOnlyList<string> tools, IReadOnlyList<ProposedAction> actions) =>
            new(true, text, tools, actions);
        public static AssistantResult Fail(string error) => new(false, error, Array.Empty<string>(), Array.Empty<ProposedAction>());
    }

    /// <summary>A change the assistant prepared; it only happens if the user confirms it.</summary>
    public sealed record ProposedAction(string Id, string Summary, DateTimeOffset ExpiresAt);

    public sealed record ActionOutcome(bool Success, string Message, string? CheckoutUrl = null);

    public sealed record PaymentStart(bool Success, string? CheckoutUrl, string Error);
}
