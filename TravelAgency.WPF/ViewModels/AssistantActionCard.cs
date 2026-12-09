using System;
using System.Threading.Tasks;
using System.Windows.Input;
using TravelAgency.WPF.Commands;
using TravelAgency.WPF.Services;

namespace TravelAgency.WPF.ViewModels
{
    /// <summary>
    /// A change the assistant prepared, shown under its answer. Nothing happens until the user presses
    /// Confirm; that click is what the server treats as the user's consent.
    /// </summary>
    public sealed class AssistantActionCard : ViewModelBase
    {
        private readonly AssistantApiClient _assistant;
        private readonly Action _onDone;
        private bool _isOpen = true;
        private bool _isWorking;
        private string _status;
        private bool _succeeded;

        public AssistantActionCard(AssistantApiClient assistant, ProposedAction action, Action onDone)
        {
            _assistant = assistant;
            _onDone = onDone;
            Id = action.Id;
            Summary = action.Summary;
            _status = $"Waiting for your confirmation (valid until {action.ExpiresAt.ToLocalTime():HH:mm}).";

            ConfirmCommand = new AsyncRelayCommand(ConfirmAsync, () => IsOpen && !_isWorking);
            DismissCommand = new AsyncRelayCommand(DismissAsync, () => IsOpen && !_isWorking);
        }

        public string Id { get; }
        public string Summary { get; }
        public ICommand ConfirmCommand { get; }
        public ICommand DismissCommand { get; }

        public bool IsOpen
        {
            get => _isOpen;
            private set => Set(ref _isOpen, value);
        }

        public bool Succeeded
        {
            get => _succeeded;
            private set => Set(ref _succeeded, value);
        }

        public string Status
        {
            get => _status;
            private set => Set(ref _status, value);
        }

        private async Task ConfirmAsync()
        {
            SetWorking(true);
            Status = "Working…";
            var outcome = await _assistant.ConfirmActionAsync(Id);
            IsOpen = false;
            SetWorking(false);
            Succeeded = outcome.Success;
            Status = outcome.Success ? "Done: " + outcome.Message : "Not done: " + outcome.Message;
            if (outcome.Success)
                _onDone();
        }

        private async Task DismissAsync()
        {
            SetWorking(true);
            await _assistant.DismissActionAsync(Id);
            IsOpen = false;
            SetWorking(false);
            Status = "Cancelled. Nothing was changed.";
        }

        private void SetWorking(bool working)
        {
            _isWorking = working;
            ((AsyncRelayCommand)ConfirmCommand).RaiseCanExecuteChanged();
            ((AsyncRelayCommand)DismissCommand).RaiseCanExecuteChanged();
        }
    }
}
