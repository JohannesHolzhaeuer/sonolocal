using Microsoft.UI.Xaml;
using Windows.Graphics;
using Transcribe.App.Wizard;
using Transcribe.Core;

namespace Transcribe.App;

/// <summary>
/// The main window. On first start (no saved setup) it shows the setup wizard;
/// afterwards it shows a status view with the option to re-run the wizard.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly SetupService _service;
    private readonly SetupContext _context;
    private readonly List<WizardPage> _pages;
    private int _page;
    private WizardPage? _currentPage;
    private bool _wizardActive;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new SizeInt32(940, 680));
        _service = new SetupService();
        _context = new SetupContext();
        _pages = new List<WizardPage>
        {
            new WelcomePage(),
            new SystemPage(),
            new ToolsPage(),
            new ModelsPage(),
            new RecordingsPage(),
            new DonePage(),
        };

        if (_service.IsConfigured())
        {
            ShowMainView();
        }
        else
        {
            _ = NavigateTo(0);
        }
    }

    // -- wizard -------------------------------------------------------------

    private async Task NavigateTo(int index)
    {
        _wizardActive = true;
        NavBar.Visibility = Visibility.Visible;
        _page = index;
        if (_currentPage is not null)
        {
            _currentPage.StateChanged -= Page_StateChanged;
        }

        var page = _pages[index];
        _currentPage = page;
        PageHost.Content = page;
        page.StateChanged += Page_StateChanged;
        try
        {
            await page.LoadAsync(_context);
        }
        finally
        {
            UpdateNavButtons();
        }
    }

    private void Page_StateChanged(object? sender, EventArgs e) => UpdateNavButtons();

    private void UpdateNavButtons()
    {
        var page = _pages[_page];
        StepText.Text = $"{page.Title}  ({_page + 1} of {_pages.Count})";
        BackButton.IsEnabled = _page > 0;
        NextButton.Content = _page == _pages.Count - 1 ? "Finish" : "Next";
        NextButton.IsEnabled = page.CanGoForward(_context);
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (_page > 0)
        {
            _ = NavigateTo(_page - 1);
        }
    }

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (_page == _pages.Count - 1)
        {
            // Finish: the DonePage persisted the setup; go to the status view.
            ShowMainView();
            return;
        }

        _ = NavigateTo(_page + 1);
    }

    // -- main (already configured) view ---------------------------------------

    private void ShowMainView()
    {
        _wizardActive = false;
        NavBar.Visibility = Visibility.Collapsed;
        PageHost.Content = new MainView(_service, _context, this, OnRerunSetup);
    }

    private void OnRerunSetup() => _ = NavigateTo(0);
}
