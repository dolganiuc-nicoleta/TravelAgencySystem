using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using TravelAgency.WPF.Commands;
using TravelAgency.WPF.Services;

namespace TravelAgency.WPF.ViewModels
{
    public sealed class AssistantViewModel : ViewModelBase
    {
        private readonly AssistantApiClient _assistant;
        private string _draft = "";
        private bool _isBusy;

        public AssistantViewModel(AssistantApiClient assistant, bool isAgent)
        {
            _assistant = assistant ?? throw new ArgumentNullException(nameof(assistant));
            IsAgent = isAgent;

            Suggestions = isAgent
                ? ["Which booking requests are waiting for approval?", "Which packages are almost sold out?", "Give me an overview of the agency."]
                : ["Find me a beach holiday in July under 800 EUR.", "What city breaks do you have?", "What is the status of my bookings?"];

            SendCommand = new AsyncRelayCommand(() => SendAsync(Draft), () => !IsBusy && !string.IsNullOrWhiteSpace(Draft));
            AskSuggestionCommand = new RelayCommand<string>(s => _ = SendAsync(s ?? ""), _ => !IsBusy);
            NewConversationCommand = new AsyncRelayCommand(NewConversationAsync, () => !IsBusy);

            AddWelcome();
        }

        public bool IsAgent { get; }

        /// <summary>Called after the user confirms a change, so the main window can reload its booking lists.</summary>
        public Action? BookingsChanged { get; set; }
        public string Title => IsAgent ? "AI Assistant — agent" : "AI Travel Assistant";
        public ObservableCollection<ChatLine> Messages { get; } = new();
        public IReadOnlyList<string> Suggestions { get; }
        public bool ShowSuggestions => Messages.Count <= 1;

        public ICommand SendCommand { get; }
        public ICommand AskSuggestionCommand { get; }
        public ICommand NewConversationCommand { get; }

        public string Draft
        {
            get => _draft;
            set
            {
                if (Set(ref _draft, value))
                    RefreshCommands();
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (Set(ref _isBusy, value))
                    RefreshCommands();
            }
        }

        private async Task SendAsync(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length == 0 || IsBusy)
                return;

            Draft = "";
            Messages.Add(ChatLine.User(text));
            OnPropertyChanged(nameof(ShowSuggestions));
            IsBusy = true;
            try
            {
                var result = await _assistant.SendAsync(text);
                Messages.Add(result.Success
                    ? ChatLine.Assistant(
                        string.IsNullOrWhiteSpace(result.Text) ? "(no answer)" : result.Text,
                        DescribeTools(result.ToolsUsed),
                        result.Actions.Select(a => new AssistantActionCard(_assistant, a, () => BookingsChanged?.Invoke())).ToList())
                    : ChatLine.Error(result.Text));
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task NewConversationAsync()
        {
            // Unconfirmed actions leave with the conversation they belong to.
            foreach (var card in Messages.SelectMany(m => m.Actions).Where(a => a.IsOpen).ToList())
                await _assistant.DismissActionAsync(card.Id);
            await _assistant.StartNewConversationAsync();
            Messages.Clear();
            AddWelcome();
            OnPropertyChanged(nameof(ShowSuggestions));
        }

        private void AddWelcome() => Messages.Add(ChatLine.Assistant(IsAgent
            ? "Hi! I can look up bookings and packages for you. What do you need?"
            : "Hi! Tell me where, when and roughly how much you'd like to spend, and I'll find matching trips from our catalog.", ""));

        // Shows which agency data the answer is based on, so users can see it isn't made up.
        private static string DescribeTools(IReadOnlyList<string> tools)
        {
            if (tools.Count == 0)
                return "";

            var labels = tools.Distinct().Select(t => t switch
            {
                "search_packages" => "searched packages",
                "get_package_details" => "opened package details",
                "get_my_bookings" => "checked your bookings",
                "list_bookings" => "listed bookings",
                "get_agency_overview" => "read the agency overview",
                "propose_booking" or "propose_cancel_booking" or
                "propose_approve_booking" or "propose_reject_booking" or "propose_payment" => "checked the booking rules",
                _ => t
            });
            return "Based on agency data: " + string.Join(", ", labels);
        }

        private void RefreshCommands()
        {
            ((AsyncRelayCommand)SendCommand).RaiseCanExecuteChanged();
            ((RelayCommand<string>)AskSuggestionCommand).RaiseCanExecuteChanged();
            ((AsyncRelayCommand)NewConversationCommand).RaiseCanExecuteChanged();
        }
    }

    public sealed class ChatLine
    {
        public string Text { get; private init; } = "";
        public string Footnote { get; private init; } = "";
        public bool IsUser { get; private init; }
        public bool IsError { get; private init; }
        public bool HasFootnote => Footnote.Length > 0;
        public IReadOnlyList<AssistantActionCard> Actions { get; private init; } = Array.Empty<AssistantActionCard>();
        public bool HasActions => Actions.Count > 0;

        public static ChatLine User(string text) => new() { Text = text, IsUser = true };
        public static ChatLine Assistant(string text, string footnote, IReadOnlyList<AssistantActionCard>? actions = null) =>
            new() { Text = text, Footnote = footnote, Actions = actions ?? Array.Empty<AssistantActionCard>() };
        public static ChatLine Error(string text) => new() { Text = text, IsError = true };
    }
}
