namespace FsCopilot.Views;

using ViewModels;

public partial class UpdateAvailableWindow : Window
{
    public UpdateAvailableWindow(UpdateAvailableViewModel vm)
    {
        InitializeComponent();

        DataContext = vm;

        vm.CloseRequested += () => Close();
        Closed += (_, _) => vm.Closed();

        // The versions sit in a grid a screen reader only finds by exploring; put them where
        // focus lands, on the button that acts on them.
        Avalonia.Automation.AutomationProperties.SetHelpText(InstallButton,
            $"Version {vm.LatestVersion}, you have {vm.CurrentVersion}");
        Opened += (_, _) => InstallButton.Focus();
    }
}
