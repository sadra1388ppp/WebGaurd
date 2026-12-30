using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace WebGaurd.Desktop;

public partial class MainWindow : Window
{
    private readonly Backend _backend = new();

    private readonly DispatcherTimer _monitorTimer = new()
    {
        Interval = TimeSpan.FromMinutes(5)
    };

    private bool _isBusy;
    private bool _databaseReady;

    public MainWindow()
    {
        InitializeComponent();
        Closed += (_, _) => _monitorTimer.Stop();
        _monitorTimer.Tick += async (_, _) => await MonitorSavedWebsitesAsync();
    }

    private void DashboardNav_Click(object sender, RoutedEventArgs e) =>
        ShowPage(DashboardPage, DashboardNavButton);

    private void DetectorNav_Click(object sender, RoutedEventArgs e) =>
        ShowPage(DetectorPage, DetectorNavButton);

    private void WebsitesNav_Click(object sender, RoutedEventArgs e) =>
        ShowPage(WebsitesPage, WebsitesNavButton);

    private void EventsNav_Click(object sender, RoutedEventArgs e) =>
        ShowPage(EventsPage, EventsNavButton);

    private void SettingsNav_Click(object sender, RoutedEventArgs e) =>
        ShowPage(SettingsPage, SettingsNavButton);

    private void ShowPage(Grid page, Button selectedButton)
    {
        DashboardPage.Visibility = Visibility.Collapsed;
        DetectorPage.Visibility = Visibility.Collapsed;
        WebsitesPage.Visibility = Visibility.Collapsed;
        EventsPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Collapsed;

        page.Visibility = Visibility.Visible;

        foreach (var button in new[]
        {
            DashboardNavButton, DetectorNavButton, WebsitesNavButton,
            EventsNavButton, SettingsNavButton
        })
        {
            button.Background = Brushes.Transparent;
            button.Foreground = new SolidColorBrush(Color.FromRgb(170, 183, 202));
        }

        selectedButton.Background = new SolidColorBrush(Color.FromRgb(49, 95, 229));
        selectedButton.Foreground = Brushes.White;
    }

    private void AutoMonitoring_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;

        UpdateMonitoringSchedule();
        StatusText.Text = AutoMonitoringToggle.IsChecked == true
            ? "Automatic monitoring enabled."
            : "Automatic monitoring paused. Manual scans are still available.";
    }

    private void ScanInterval_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || ScanIntervalCombo.SelectedItem is not ComboBoxItem item ||
            !int.TryParse(item.Tag?.ToString(), out var minutes))
            return;

        _monitorTimer.Interval = TimeSpan.FromMinutes(minutes);
        StatusText.Text = $"Automatic scan interval set to every {minutes} minute(s).";
    }

    private void UpdateMonitoringSchedule()
    {
        if (_databaseReady && AutoMonitoringToggle.IsChecked == true)
        {
            _monitorTimer.Start();
            SidebarStatusText.Text = "AUTOMATIC MONITORING ON";
        }
        else
        {
            _monitorTimer.Stop();
            SidebarStatusText.Text = _databaseReady
                ? "MONITORING PAUSED"
                : "DATABASE OFFLINE";
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Connecting to MariaDB...";
        DatabaseStatusText.Text = "Connecting to MariaDB...";
        DashboardDatabaseText.Text = "Connecting to MariaDB...";

        try
        {
            var database = await _backend.InitializeDatabaseAsync();

            _databaseReady = true;
            DatabaseStatusText.Text = $"Connected to {database.DatabaseName}";
            DashboardDatabaseText.Text =
                $"MariaDB connected · {database.WebsiteCount} saved website(s)";

            await RefreshDashboardAsync();
            UpdateMonitoringSchedule();

            StatusText.Text =
                $"Connected to {database.DatabaseName}. {database.WebsiteCount} website(s) saved.";

            if (database.WebsiteCount > 0 && AutoMonitoringToggle.IsChecked == true)
                await MonitorSavedWebsitesAsync();
        }
        catch (Exception ex)
        {
            _databaseReady = false;
            DatabaseStatusText.Text = "MariaDB connection failed.";
            DashboardDatabaseText.Text = "Database connection needs attention.";
            UpdateMonitoringSchedule();
            ShowError("DATABASE ERROR", ex);
        }
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        await CheckWebsiteAsync(false);
    }

    private async void UpdateBaseline_Click(object sender, RoutedEventArgs e)
    {
        await CheckWebsiteAsync(true);
    }

    private async void ScanNow_Click(object sender, RoutedEventArgs e)
    {
        await MonitorSavedWebsitesAsync();
    }

    private async Task CheckWebsiteAsync(bool updateBaseline)
    {
        if (!Backend.TryCreateWebsiteUri(UrlBox.Text, out var uri))
        {
            StatusText.Text = "Enter a valid HTTP or HTTPS website URL.";
            return;
        }

        if (_isBusy)
            return;

        if (!_databaseReady)
        {
            StatusText.Text = "Database is not connected. Check the MariaDB connection first.";
            return;
        }

        _isBusy = true;
        SetButtons(false);
        StatusText.Text = "Checking website...";

        try
        {
            StatusText.Text = await _backend.CheckWebsiteAsync(uri, updateBaseline);
        }
        catch (Exception ex)
        {
            ShowError("WEBSITE CHECK ERROR", ex);
        }
        finally
        {
            _isBusy = false;
            SetButtons(true);
            await RefreshDashboardAsync();
        }
    }

    private async void AddWebsite_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        if (!_databaseReady)
        {
            StatusText.Text = "Database is not connected.";
            return;
        }

        if (!Backend.TryCreateWebsiteUri(WebsiteUrlInput.Text, out var uri))
        {
            StatusText.Text = "Enter a valid HTTP or HTTPS website URL.";
            return;
        }

        _isBusy = true;
        SetButtons(false);
        StatusText.Text = "Adding website and saving its baseline...";

        try
        {
            var result = await _backend.AddWebsiteAsync(uri);

            if (result.StartsWith("Baseline saved", StringComparison.Ordinal))
            {
                WebsiteUrlInput.Clear();
                StatusText.Text =
                    "Website added. Its current content is now the approved baseline.";
            }
            else
            {
                StatusText.Text = result;
            }
        }
        catch (Exception ex)
        {
            ShowError("ADD WEBSITE ERROR", ex);
        }
        finally
        {
            _isBusy = false;
            SetButtons(true);
            await RefreshDashboardAsync();
        }
    }

    private async void RemoveWebsite_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        if (WebsitesGrid.SelectedItem is not WebsiteRow selected)
        {
            StatusText.Text = "Select a website from the list first.";
            return;
        }

        var answer = MessageBox.Show(
            $"Remove {selected.Url} and its event history?",
            "Remove website",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes)
            return;

        _isBusy = true;
        SetButtons(false);

        try
        {
            await _backend.RemoveWebsiteAsync(selected.Url);
            StatusText.Text = "Website and its event history were removed.";
        }
        catch (Exception ex)
        {
            ShowError("REMOVE WEBSITE ERROR", ex);
        }
        finally
        {
            _isBusy = false;
            SetButtons(true);
            await RefreshDashboardAsync();
        }
    }

    private async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        if (MessageBox.Show(
                "Clear all event history? Website registrations and approved baselines will be kept.",
                "Clear event history",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        _isBusy = true;
        SetButtons(false);

        try
        {
            var deleted = await _backend.ClearHistoryAsync();
            StatusText.Text =
                $"{deleted} event record(s) cleared. Website baselines were kept.";
        }
        catch (Exception ex)
        {
            ShowError("CLEAR HISTORY ERROR", ex);
        }
        finally
        {
            _isBusy = false;
            SetButtons(true);
            await RefreshDashboardAsync();
        }
    }

    private async Task MonitorSavedWebsitesAsync()
    {
        if (_isBusy)
            return;

        _isBusy = true;
        SetButtons(false);

        try
        {
            StatusText.Text = await _backend.MonitorSavedWebsitesAsync();
        }
        catch (Exception ex)
        {
            ShowError("MONITORING ERROR", ex);
        }
        finally
        {
            _isBusy = false;
            SetButtons(true);
            await RefreshDashboardAsync();
        }
    }

    private async Task RefreshDashboardAsync()
    {
        try
        {
            var dashboard = await _backend.GetDashboardSnapshotAsync();

            WebsiteCountText.Text = dashboard.WebsiteCount.ToString();
            AlertCountText.Text = dashboard.AlertCount.ToString();
            LastScanText.Text = dashboard.LastScan;
            DashboardDatabaseText.Text = dashboard.DatabaseStatus;

            WebsitesGrid.ItemsSource = dashboard.Websites;
            DashboardEventsGrid.ItemsSource = dashboard.RecentEvents;
            AllEventsGrid.ItemsSource = dashboard.Events;
        }
        catch (Exception ex)
        {
            var error = ex.GetBaseException();
            DashboardDatabaseText.Text = "Dashboard data unavailable.";
            StatusText.Text = "Dashboard error: " + error.Message;
        }
    }

    private void ShowError(string title, Exception ex)
    {
        var error = ex.GetBaseException();
        StatusText.Text = $"{title}: {error.Message}";
        MessageBox.Show(StatusText.Text, "WebGaurd",
            MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void SetButtons(bool enabled)
    {
        CheckButton.IsEnabled = enabled;
        UpdateBaselineButton.IsEnabled = enabled;
        ScanNowButton.IsEnabled = enabled;
        AddWebsiteButton.IsEnabled = enabled;
        RemoveWebsiteButton.IsEnabled = enabled;
        ClearHistoryButton.IsEnabled = enabled;
    }
}