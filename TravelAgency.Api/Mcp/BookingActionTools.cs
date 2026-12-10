using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;
using TravelAgency.Api.Auth;
using TravelAgency.Api.Bookings;
using TravelAgency.Api.Payments;

namespace TravelAgency.Api.Mcp;

/// <summary>
/// Tools that prepare a booking change for the user to confirm. None of them changes anything: each
/// checks the change against the booking rules and returns a confirmation id. Only the user's own
/// confirm request (the Confirm button in the app) carries it out.
/// </summary>
[McpServerToolType]
[Authorize(Roles = ApiAuth.AssistantRoles)]
public sealed class BookingActionTools(
    BookingActions bookings,
    BookingPayments payments,
    PendingActions pending,
    IHttpContextAccessor httpContextAccessor)
{
    private const string AwaitingNote =
        "Nothing has been changed yet. The app now shows the user a Confirm button for this action; " +
        "it only happens if they press it.";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private ClaimsPrincipal User => httpContextAccessor.HttpContext!.User;

    [McpServerTool(Name = "propose_booking", Destructive = false)]
    [Description("Client only. Prepares a booking request for one package, optionally with extras " +
                 "(Airport Transfer, Insurance, Free Cancellation, Guided Tour). Checks that the package can be booked " +
                 "and returns the total price. Does not book: the client must confirm in the app.")]
    [Authorize(Roles = "Client")]
    public async Task<string> ProposeBookingAsync(
        [Description("The package id, as returned by search_packages.")] int packageId,
        [Description("Optional extras by name.")] string[]? extras = null,
        CancellationToken ct = default)
    {
        var check = await bookings.SubmitAsync(User.GetUsername(), packageId, extras, dryRun: true, ct);
        return Propose(check, PendingActionKind.SubmitBooking, packageId, extras);
    }

    [McpServerTool(Name = "propose_cancel_booking", Destructive = false)]
    [Description("Client only. Prepares cancelling one of the client's own pending booking requests. " +
                 "Does not cancel: the client must confirm in the app.")]
    [Authorize(Roles = "Client")]
    public async Task<string> ProposeCancelAsync(
        [Description("The booking id, as returned by get_my_bookings.")] int bookingId,
        CancellationToken ct = default)
    {
        var check = await bookings.CancelAsync(User.GetUsername(), bookingId, dryRun: true, ct);
        return Propose(check, PendingActionKind.CancelBooking, bookingId);
    }


    [McpServerTool(Name = "propose_payment", Destructive = false)]
    [Description("Client only. Prepares paying for one of the client's own bookings, which must be Confirmed and not yet paid. " +
                 "The amount is the booking's total. Does not charge anything: when the client confirms in the app, " +
                 "Stripe's secure payment page opens in their browser and they pay there.")]
    [Authorize(Roles = "Client")]
    public async Task<string> ProposePaymentAsync(
        [Description("The booking id, as returned by get_my_bookings.")] int bookingId,
        CancellationToken ct = default)
    {
        var check = await payments.StartCheckoutAsync(User.GetUsername(), bookingId, dryRun: true, ct);
        return Propose(new BookingActionResult(check.Success, check.Message, bookingId, check.Summary),
            PendingActionKind.PayBooking, bookingId);
    }

    [McpServerTool(Name = "propose_approve_booking", Destructive = false)]
    [Description("Agent only. Prepares approving a pending booking request, after running the agency's approval " +
                 "checks (client, package, status, seats, price). Does not approve: the agent must confirm in the app.")]
    [Authorize(Roles = "Agent")]
    public async Task<string> ProposeApproveAsync(
        [Description("The booking id, as returned by list_bookings.")] int bookingId,
        CancellationToken ct = default)
    {
        var check = await bookings.ApproveAsync(bookingId, dryRun: true, ct);
        return Propose(check, PendingActionKind.ApproveBooking, bookingId);
    }

    [McpServerTool(Name = "propose_reject_booking", Destructive = false)]
    [Description("Agent only. Prepares rejecting a pending booking request. " +
                 "Does not reject: the agent must confirm in the app.")]
    [Authorize(Roles = "Agent")]
    public async Task<string> ProposeRejectAsync(
        [Description("The booking id, as returned by list_bookings.")] int bookingId,
        CancellationToken ct = default)
    {
        var check = await bookings.RejectAsync(bookingId, dryRun: true, ct);
        return Propose(check, PendingActionKind.RejectBooking, bookingId);
    }

    [McpServerTool(Name = "propose_refund_booking", Destructive = false)]
    [Description("Agent only. Prepares cancelling a paid, confirmed booking and refunding the full amount to the client's " +
                 "card through Stripe; the seat becomes free again. Does not refund: the agent must confirm in the app.")]
    [Authorize(Roles = "Agent")]
    public async Task<string> ProposeRefundAsync(
        [Description("The booking id, as returned by list_bookings.")] int bookingId,
        CancellationToken ct = default)
    {
        var check = await payments.RefundAndCancelAsync(bookingId, dryRun: true, ct);
        return Propose(new BookingActionResult(check.Success, check.Message, bookingId, check.Summary),
            PendingActionKind.RefundBooking, bookingId);
    }

    private string Propose(BookingActionResult check, PendingActionKind kind, int targetId, string[]? extras = null)
    {
        if (!check.Success)
            return JsonSerializer.Serialize(new { error = check.Message }, Json);

        var action = pending.Add(User, kind, targetId, extras, check.Summary ?? check.Message);
        return JsonSerializer.Serialize(new
        {
            status = "awaiting_user_confirmation",
            confirmationId = action.Id,
            summary = action.Summary,
            expiresInMinutes = (int)PendingActions.Lifetime.TotalMinutes,
            note = AwaitingNote
        }, Json);
    }
}
