using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Microsoft.Extensions.DependencyInjection;
using TravelAgency.WPF.Services;
using TravelAgency.WPF.ViewModels;

namespace TravelAgency.WPF.Views.Common
{
    public partial class AssistantWindow : Window
    {
        private AssistantWindow(AssistantViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
            // Keep the newest message in view.
            viewModel.Messages.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Add)
                    Dispatcher.InvokeAsync(ChatScroll.ScrollToEnd);
            };
            Loaded += (_, _) => DraftBox.Focus();
        }

        /// <summary>
        /// Opens the assistant next to the current workspace (not modal, so the user can keep browsing),
        /// or brings the already open one to the front. The conversation survives closing the window.
        /// </summary>
        /// <param name="isAgent">Which assistant to start (only used for a new conversation).</param>
        /// <param name="onBookingsChanged">Runs after the user confirms a change the assistant prepared.</param>
        public static void ShowSingle(bool isAgent, System.Action? onBookingsChanged = null)
        {
            _viewModel ??= new AssistantViewModel(App.Services.GetRequiredService<AssistantApiClient>(), isAgent);
            _viewModel.BookingsChanged = onBookingsChanged;

            var open = Application.Current.Windows.OfType<AssistantWindow>().FirstOrDefault();
            if (open != null)
            {
                if (open.WindowState == WindowState.Minimized)
                    open.WindowState = WindowState.Normal;
                open.Activate();
                return;
            }

            var window = new AssistantWindow(_viewModel);
            window.SetOwnerSafe();
            window.Show();
        }

        /// <summary>Closes the window and drops the conversation (used on logout).</summary>
        public static void Reset()
        {
            foreach (var w in Application.Current.Windows.OfType<AssistantWindow>().ToList())
                w.Close();
            _viewModel = null;
        }

        // One conversation per signed-in session, kept while the window is closed.
        private static AssistantViewModel? _viewModel;

        private void DraftBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                return;

            e.Handled = true;
            if (DataContext is AssistantViewModel vm && vm.SendCommand.CanExecute(null))
                vm.SendCommand.Execute(null);
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
