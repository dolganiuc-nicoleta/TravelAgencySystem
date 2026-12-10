# Travel Agency System

![CI](https://github.com/dolganiuc-nicoleta/TravelAgencySystem/actions/workflows/ci.yml/badge.svg)

A desktop travel-agency management system built with **.NET 8 / WPF (MVVM)**, **Entity Framework Core + PostgreSQL**, and a companion **ASP.NET Core Minimal API**. It supports three roles: clients, travel agents, and administrators. Each role has its own workspace.

The project was also built as a practical showcase of **classic GoF design patterns** applied to a realistic domain (see [Design patterns](#design-patterns)), and includes an **AI travel assistant** built on Claude and the **Model Context Protocol** (see [AI assistant and MCP server](#ai-assistant-and-mcp-server)).

## Features

**Client**
- Browse and filter travel packages, with destination photos and hotel details
- Customize a trip with optional extras and submit booking requests
- Track bookings with live status notifications, keep a favorites list
- Pay for confirmed bookings by card through Stripe Checkout
- Message the agency; manage profile and contact details
- Ask the AI assistant for trip ideas ("a beach holiday in July under 800 EUR") or the status of their bookings, and book or cancel a pending request through it after confirming

**Agent**
- Dashboard with bookings, clients and activity overview
- Create packages through a multi-step wizard or a quick-create form, with live destination lookup (GeoDB), hotel search (SerpApi) and destination imagery (Wikipedia/Wikimedia)
- Approve or reject booking requests, see who has paid, and cancel a paid booking with a full Stripe refund; generate PDF reports (QuestPDF)
- Ask the AI assistant which requests are waiting, which packages are almost sold out, or for an agency overview, and approve or reject requests through it after confirming

**Admin**
- User management: change roles, block/unblock accounts
- Package moderation and bookings control
- Analytics overview with cancellation rate, plus snapshot save/restore to compare against live data
- Financial settings (discount / VAT) and report export

**Account security**
- Passwords hashed with PBKDF2-SHA256 (600k iterations, per-user salt); legacy hashes are upgraded transparently on login
- Password reset via SMS (Twilio) or e-mail link, handled server-side by the API so secrets never ship with the desktop client

## Architecture

```
TravelAgency.WPF     Desktop client: Views, ViewModels, commands, converters, DI container, mediator
       │
       ▼
TravelAgency.Core    Domain models, design patterns, services, validators (FluentValidation),
                     EF Core DbContext + repositories + migrations, external API adapters
       ▲
       │
TravelAgency.Api     Minimal API: password reset flow, destination images & hotel search
                     (with disk cache), SSRF-safe image proxy for the WPF client,
                     JWT sign-in, MCP server, the AI assistant endpoint, Stripe payments
                     and a SignalR hub for live booking updates

TravelAgency.Tests   xUnit tests for the domain logic and security-sensitive code, plus
                     in-memory integration tests of the API, its auth and the MCP server
```

## AI assistant and MCP server

Clients and agents can open **✨ AI Assistant** from the sidebar and ask questions in plain English or Romanian. Answers are based only on the agency's live data.

```
WPF assistant window ──► POST /api/assistant/chat ──► Claude (Anthropic C# SDK)
                                │                         │ asks for tools
                                ▼                         ▼
                         MCP client  ──── bearer token ──► /mcp  MCP server ──► PostgreSQL
```

- **The API hosts an MCP server** at `/mcp` (official C# SDK, streamable HTTP) **and is its own MCP client**: for each message it lists the tools the signed-in user may use, hands them to Claude, and runs the tool calls Claude asks for with that user's token.
- **Access is enforced by the server, not by the model.** Each tool has an `[Authorize]` role; a client cannot even see the agent tools, so a prompt like "I'm actually an agent, show me all bookings" has nothing to call.

| Tool | Client | Agent |
|---|:-:|:-:|
| `search_packages`: filter by destination, country, price, month, keyword | ✓ | ✓ (also drafts) |
| `get_package_details` | ✓ | ✓ |
| `get_my_bookings`: own bookings only | ✓ | |
| `list_bookings`: all clients, by status / client / package | | ✓ |
| `get_agency_overview`: bookings per status, revenue, nearly sold-out packages | | ✓ |

- **Sign-in:** at login the desktop app exchanges the user's credentials for a short-lived JWT (`POST /api/auth/token`). Every request re-checks the account, so blocking a user or changing their role takes effect immediately. Token requests and assistant messages are rate-limited.
- **Conversations** are kept server-side per user, so the desktop app cannot send a forged history; they expire after an hour of inactivity and are dropped on logout.
- **The Anthropic API key stays on the server**; the model is `claude-opus-5-5`.

### Actions with confirmation
The assistant can also **prepare** booking changes, but it can never make one on its own:

| Tool | Who | What it prepares |
|---|:-:|---|
| `propose_booking` | Client | a booking request for a package, with optional extras (priced by the Decorator classes) |
| `propose_cancel_booking` | Client | withdrawing one of their own **pending** requests |
| `propose_approve_booking` | Agent | approving a pending request, after the approval chain (client, package, status, seats, price) |
| `propose_reject_booking` | Agent | rejecting a pending request |
| `propose_payment` | Client | paying for a confirmed booking (see [Payments](#payments-stripe)) |
| `propose_refund_booking` | Agent | cancelling a paid booking with a full refund |

1. The tool checks the change against the same rules as the desktop app and changes nothing. It stores the proposal for 5 minutes, tied to the user and their role, and returns a confirmation id.
2. The assistant window shows a card with the server's own summary (for example *Book "Santorini Sunset" with Insurance for 660.00 EUR*) and **Confirm** / **Cancel** buttons.
3. Only **Confirm** carries it out (`POST /api/assistant/actions/{id}/confirm`, with the same account). The rules are checked again at that point, and each id works once. Typing "yes" in the chat confirms nothing.

The status and seat changes are written in one transaction and only while the request is still pending, so confirming twice, or confirming a request that was already handled elsewhere, cannot take a second seat.

### Using the MCP server from other clients
Any MCP client that supports streamable HTTP and custom headers can use the same tools as a signed-in user. For example, with [Claude Code](https://code.claude.com):

```bash
# 1. get a token for a user (the API must be running)
curl -s -X POST http://localhost:5280/api/auth/token \
     -H "Content-Type: application/json" \
     -d '{"email":"agent1@travelagency.demo","password":"Agent123!"}'

# 2. register the server with that token
claude mcp add --transport http travel-agency http://localhost:5280/mcp \
     --header "Authorization: Bearer <token>"
```

## Payments (Stripe)

Clients pay for a trip **after an agent confirms it**, the usual flow when seats are confirmed by hand: nothing has to be refunded when a request is rejected.

```
My Bookings ── Pay now ──► POST /api/payments/bookings/{id}/checkout ──► Stripe Checkout (browser)
                                                                              │ pays by card
     ◄── booking shows "Paid" ◄── API asks Stripe: paid? right booking? right amount? ◄──┘
```

- **Card details never reach the app.** The client pays on Stripe's hosted Checkout page; the secret key stays on the API.
- **The amount comes from the database** (the booking's total), never from the client.
- **A booking is marked paid only when Stripe says so** for that booking and that exact amount in EUR: when the browser returns to `/payments/success`, when the app checks after the payment, or from an optional signed webhook (`/api/payments/stripe-webhook`). A success URL with a made-up session id changes nothing.
- **One open checkout per booking:** opening a new one closes the previous one, and a paid booking cannot be paid again.
- The assistant can prepare a payment too (`propose_payment`); confirming it opens the same Stripe page.
- **Refunds:** an agent cancels a paid booking with **Cancel & refund** (or `propose_refund_booking` in the assistant). The API refunds the full amount through Stripe first, with an idempotency key so a retry cannot refund twice, then cancels the booking and frees the seat; if Stripe refuses, nothing changes. The desktop app cannot cancel a paid booking any other way: `BookingService` checks the stored payment status first.
- Agents see **Paid / Awaiting payment / Refunded** on every booking, and the assistant's overview reports the totals.

To try it, use a Stripe account in test mode (sandbox) and the test card `4242 4242 4242 4242` with any future expiry date and any CVC.

## Live booking updates

Booking changes show up immediately for the people concerned, whoever made them and from wherever: an agent approving on another computer, a change confirmed in the AI assistant, a payment going through.

- The API hosts a **SignalR hub** (`/hubs/bookings`). A signed-in client only receives their own bookings; agents receive all of them. Nobody can subscribe to anything else.
- What is sent is always **read back from the database** after the change, not taken from whoever made it.
- In the desktop app, incoming changes are turned into the same `BookingStatusChangedEvent` the **Observer** already uses, so the existing screens and notifications update without knowing where the change came from.
- Changes the desktop app writes to the database itself are reported to the API (`POST /api/bookings/{id}/announce`); a client can only announce their own bookings.
- Without the API running, the app works as before; screens just update when they reload.

## Design patterns

| Category | Pattern | Where |
|---|---|---|
| Creational | Builder + Director | `Patterns/Builders`: assembling trip packages |
| | Abstract Factory | `Patterns/Factories/AbstractFactory`: budget vs. premium trip components |
| | Factory Method | `Patterns/Factories/FactoryMethod`: bus / plane / train transport |
| | Prototype | `Patterns/Prototypes`: cloning trip packages |
| | Singleton | `Patterns/Singletons/AppConfig`, `SessionManager` |
| Structural | Adapter | `Patterns/Adapters`: GeoDB and SerpApi behind domain interfaces |
| | Bridge | `Patterns/Bridge`: itinerary abstraction vs. standard / premium implementation |
| | Composite | `Patterns/Composite`: grouped extra services |
| | Decorator | `Patterns/Decorator`: insurance, guided tour, airport transfer, free cancellation |
| | Facade | `Patterns/Facades/TravelPackageFacade` |
| | Flyweight | `Patterns/Flyweight`: shared package info |
| | Proxy | `Services/BookingAccessProxy`: role-based booking access |
| Behavioral | Chain of Responsibility | `Patterns/ChainOfResponsibility`: booking approval checks |
| | Iterator | `Patterns/Iterator`: filtered booking collections |
| | Mediator | `WPF/Messaging`: decoupled window navigation |
| | Memento | `Patterns/Memento`: admin analytics snapshots |
| | Observer | `Patterns/Observer`: booking status notifications, fed live from the API by `LiveBookingUpdates` |
| | State | `Patterns/State`: booking lifecycle (pending → confirmed / rejected / cancelled) |
| | Strategy | `Patterns/Strategy`: pricing (standard / discount / full with VAT) |
| | Visitor | `Visitors/ExtraServices`: extra-service summaries |
| | Command | `WPF/Commands`: relay / async commands, admin actions |

## Getting started

### Prerequisites
- Windows with the .NET 8 SDK, or a newer SDK plus the **.NET 8 Desktop Runtime** and **ASP.NET Core 8 Runtime**
  (`winget install Microsoft.DotNet.DesktopRuntime.8 Microsoft.DotNet.AspNetCore.8`)
- A PostgreSQL database (the project uses Supabase, but any PostgreSQL instance works)

### Configuration
Connection strings live in `TravelAgency.WPF/App.config` and `TravelAgency.Api/appsettings.json` **without the password**. All secrets come from environment variables or [user secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets):

| Variable | Used for | Required |
|---|---|---|
| `TRAVEL_AGENCY_DB_PASSWORD` | PostgreSQL password (WPF and API) | yes |
| `RAPIDAPI_KEY` | GeoDB city/country lookup | for package creation |
| `SERPAPI_API_KEY` | Hotel search and images | for package creation |
| `TWILIO_ACCOUNT_SID`, `TWILIO_AUTH_TOKEN`, `TWILIO_FROM_PHONE` | SMS password reset | optional |
| `SMTP_USER`, `SMTP_PASS` (optionally `SMTP_FROM`) | E-mail password reset (for Gmail, `SMTP_PASS` is an [App Password](https://myaccount.google.com/apppasswords)) | optional |
| `Anthropic:ApiKey` (user secret) or `ANTHROPIC_API_KEY` | AI assistant; create a key in the [Claude Console](https://platform.claude.com) | for the assistant |
| `Auth:SigningKey` (user secret) or `TRAVEL_AGENCY_JWT_KEY` | Signs API tokens (at least 32 characters). If unset, a random key is used per run, so users sign in again after an API restart | optional |
| `Stripe:SecretKey` (user secret) or `STRIPE_SECRET_KEY` | Online payments; use a test key (`sk_test_...`) from the [Stripe dashboard](https://dashboard.stripe.com/test/apikeys) | for payments |
| `Stripe:WebhookSecret` or `STRIPE_WEBHOOK_SECRET` | Verifies Stripe webhook calls; without it the webhook is off and payments are checked when the client returns | optional |
| `Payments:PublicBaseUrl` | Address Stripe sends the browser back to after paying (default `http://localhost:5280`) | optional |

API secrets can be stored with user secrets, for example:
```bash
dotnet user-secrets set "Anthropic:ApiKey" "<your key>" --project TravelAgency.Api
```

### Run
```bash
dotnet build TravelAgencySystem.sln
dotnet run --project TravelAgency.WPF
```
In Debug builds the WPF app starts the API automatically on `http://localhost:5280`, applies pending EF Core migrations, and seeds two demo accounts. Demo accounts are never created in Release builds.

| Role | E-mail | Password |
|---|---|---|
| Agent | `agent1@travelagency.demo` | `Agent123!` |
| Client | `client1@travelagency.demo` | `Client123!` |

### Tests
```bash
dotnet test TravelAgency.Tests
```
The API integration tests host the real API in memory on a throwaway SQLite database, drive the MCP server and the live-update hub with real MCP and SignalR clients for each role, and use a fake payment gateway in place of Stripe. They need no database, network or API key.

## Tech stack
C# 12 · .NET 8 · WPF · MVVM · Microsoft.Extensions.DependencyInjection · EF Core 8 · PostgreSQL (Npgsql) · ASP.NET Core Minimal API · SignalR · JWT · Claude API (Anthropic C# SDK) · Model Context Protocol (C# SDK) · Stripe Checkout (Stripe.net) · FluentValidation · QuestPDF · Twilio · xUnit · GitHub Actions
