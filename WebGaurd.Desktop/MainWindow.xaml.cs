using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using MySqlConnector;

namespace WebGaurd.Desktop;

public partial class MainWindow : Window
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 5 * 1024 * 1024
    };

    private readonly DispatcherTimer _monitorTimer = new()
    {
        Interval = TimeSpan.FromMinutes(5)
    };

    private bool _isBusy;
    private bool _databaseReady;

    public MainWindow()
    {
        InitializeComponent();
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("WebGaurd/1.0");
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
        var pages = new[]
        {
            DashboardPage, DetectorPage, WebsitesPage, EventsPage, SettingsPage
        };

        foreach (var item in pages)
        {
            item.BeginAnimation(UIElement.OpacityProperty, null);
            item.Visibility = Visibility.Collapsed;
        }

        page.Opacity = 0;
        page.Visibility = Visibility.Visible;
        page.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });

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
            await using var db = new WebGaurdDbContext();
            await PrepareDatabaseAsync(db);
            await db.Database.OpenConnectionAsync();

            var connection = db.Database.GetDbConnection();
            var database = $"{connection.DataSource}/{connection.Database}";
            var count = await db.Websites.CountAsync();

            await db.Database.CloseConnectionAsync();

            _databaseReady = true;
            DatabaseStatusText.Text = $"Connected to {database}";
            DashboardDatabaseText.Text = $"MariaDB connected · {count} saved website(s)";
            await RefreshDashboardAsync();
            UpdateMonitoringSchedule();

            StatusText.Text = $"Connected to {database}. {count} website(s) saved.";

            if (count > 0 && AutoMonitoringToggle.IsChecked == true)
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


    private async void ReviewAlerts_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        _isBusy = true;
        SetButtons(false);

        try
        {
            await using var db = new WebGaurdDbContext();
            await PrepareDatabaseAsync(db);

            var websiteUrls = await db.Websites
                .Select(x => x.Url)
                .ToListAsync();

            var latestStates = await GetLatestDetectionStatesAsync(db, websiteUrls);
            var alerts = latestStates.Values
                .Where(x => x.EventType == "PotentialDefacement" && !x.IsAcknowledged)
                .ToList();

            foreach (var alert in alerts)
                alert.IsAcknowledged = true;

            await db.SaveChangesAsync();
            StatusText.Text = alerts.Count + " active alert(s) marked as reviewed.";
        }
        catch (Exception ex)
        {
            ShowError("REVIEW ERROR", ex);
        }
        finally
        {
            _isBusy = false;
            SetButtons(true);
            await RefreshDashboardAsync();
        }
    }

    private async Task CheckWebsiteAsync(bool updateBaseline)
    {
        if (!Uri.TryCreate(UrlBox.Text.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.IsLoopback || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.AbsoluteUri.Length > 512)
        {
            StatusText.Text = "Enter a valid HTTP or HTTPS website URL.";
            return;
        }

        if (_isBusy)
            return;

        _isBusy = true;
        SetButtons(false);
        StatusText.Text = "Checking website...";

        try
        {
            StatusText.Text = await CheckUrlAsync(uri, updateBaseline);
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

    private async Task<string> CheckUrlAsync(Uri uri, bool updateBaseline)
    {
        await using var db = new WebGaurdDbContext();
        await PrepareDatabaseAsync(db);

        var website = await db.Websites.SingleOrDefaultAsync(x => x.Url == uri.AbsoluteUri);

        HttpResponseMessage response;

        try
        {
            response = await Http.GetAsync(uri);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            var message = ex.GetBaseException().Message;

            if (website is not null)
            {
                website.LastCheckedAt = DateTime.UtcNow;
                await AddEventAsync(db, uri.AbsoluteUri, "ConnectionError", "Warning",
                    message, website.BaselineHash, HashText(message));
                await db.SaveChangesAsync();
            }

            return $"WEBSITE CONNECTION ERROR: {message}";
        }

        using (response)
        {
            var now = DateTime.UtcNow;
            var location = response.Headers.Location?.ToString() ?? "";
            var responseInfo = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

            if (location.Length > 0)
                responseInfo += $" | Redirect: {location}";

            if ((int)response.StatusCode >= 400)
            {
                if (website is not null)
                {
                    website.LastCheckedAt = now;
                    await AddEventAsync(db, uri.AbsoluteUri, "WebsiteError", "Warning",
                        responseInfo, website.BaselineHash, HashText(responseInfo));
                    await db.SaveChangesAsync();
                }

                return $"WEBSITE ERROR: {responseInfo}. Approved baseline was kept.";
            }

            var body = await response.Content.ReadAsStringAsync();
            var pageText = ExtractPageText(body);
            var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            var pageHash = HashText($"{(int)response.StatusCode}|{location}|{contentType}|{pageText}");

            if (website is not null)
                await RecordConnectivityRecoveryAsync(db, uri.AbsoluteUri, pageHash);

            if (website is null)
            {
                db.Websites.Add(new Website
                {
                    Url = uri.AbsoluteUri,
                    BaselineHash = pageHash,
                    BaselineCreatedAt = now,
                    LastCheckedAt = now
                });

                await AddEventAsync(db, uri.AbsoluteUri, "BaselineCreated", "Info",
                    pageText, "", pageHash);
                await db.SaveChangesAsync();
                return $"Baseline saved. {responseInfo}";
            }

            website.LastCheckedAt = now;

            if (updateBaseline)
            {
                var oldHash = website.BaselineHash;
                website.BaselineHash = pageHash;
                website.BaselineCreatedAt = now;

                await AddEventAsync(db, uri.AbsoluteUri, "BaselineUpdated", "Info",
                    pageText, oldHash, pageHash);
                await db.SaveChangesAsync();
                return $"Baseline updated and approved. {responseInfo}";
            }

            var baseline = await db.DetectionEvents
                .Where(x => x.WebsiteUrl == uri.AbsoluteUri &&
                    (x.EventType == "BaselineCreated" || x.EventType == "BaselineUpdated"))
                .OrderByDescending(x => x.DetectedAt)
                .FirstOrDefaultAsync();

            if (baseline is null)
            {
                await AddEventAsync(db, uri.AbsoluteUri, "BaselineRequired", "Warning",
                    "This website was saved by an older WebGaurd version. Review the current page and click Update Baseline to enable detailed content comparison.",
                    website.BaselineHash, pageHash);
                await db.SaveChangesAsync();
                return "BASELINE REVIEW REQUIRED: Click Update Baseline after reviewing this website.";
            }


            if (website.BaselineHash == pageHash)
            {
                var latestDetectionState = await db.DetectionEvents
                    .Where(x => x.WebsiteUrl == uri.AbsoluteUri &&
                        (x.EventType == "BaselineCreated" ||
                         x.EventType == "BaselineUpdated" ||
                         x.EventType == "BaselineRequired" ||
                         x.EventType == "PotentialDefacement" ||
                         x.EventType == "WebsiteRestored"))
                    .OrderByDescending(x => x.DetectedAt)
                    .ThenByDescending(x => x.Id)
                    .FirstOrDefaultAsync();

                if (latestDetectionState?.EventType == "PotentialDefacement")
                {
                    await AddEventAsync(db, uri.AbsoluteUri, "WebsiteRestored", "Info",
                        "The website content matches its approved baseline again.",
                        latestDetectionState.CurrentHash, pageHash);
                }

                await db.SaveChangesAsync();
                return $"No change detected. {responseInfo}";
            }

            var difference = BuildDifference(baseline.Details, pageText);
            await AddEventAsync(db, uri.AbsoluteUri, "PotentialDefacement", "High",
                difference, website.BaselineHash, pageHash);
            await db.SaveChangesAsync();

            return $"POTENTIAL DEFACEMENT: Website changes detected. {difference}";
        }
    }

    private static string ExtractPageText(string html)
    {
        html = Regex.Replace(html, @"<!--.*?-->", " ", RegexOptions.Singleline);
        html = Regex.Replace(html,
            @"<(script|style|noscript|svg)\b[^>]*>.*?</\1\s*>",
            " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        html = Regex.Replace(html,
            @"<(br|/p|/div|/h[1-6]|/li|/tr|/section|/article)\b[^>]*>",
            "\n", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"<[^>]+>", " ");
        html = WebUtility.HtmlDecode(html);

        var text = string.Join("\n", html.Split('\n')
            .Select(line => Regex.Replace(line, @"\s+", " ").Trim())
            .Where(line => line.Length > 0));

        return text.Length > 60000 ? text[..60000] : text;
    }

    private static string BuildDifference(string previous, string current)
    {
        var oldLines = previous.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        var newLines = current.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

        var removed = oldLines.Except(newLines, StringComparer.Ordinal).Take(8).ToList();
        var added = newLines.Except(oldLines, StringComparer.Ordinal).Take(8).ToList();

        if (removed.Count == 0 && added.Count == 0)
        {
            return oldLines.SequenceEqual(newLines, StringComparer.Ordinal)
                ? "The visible text is unchanged, but the HTTP response, redirect, or content type changed."
                : "The visible text order or repeated content changed.";
        }

        var result = "REMOVED CONTENT:\n" +
            (removed.Count == 0 ? "- Nothing detected" : string.Join("\n", removed.Select(x => "- " + x))) +
            "\n\nADDED CONTENT:\n" +
            (added.Count == 0 ? "- Nothing detected" : string.Join("\n", added.Select(x => "+ " + x)));

        return result.Length > 5000 ? result[..5000] : result;
    }

    private async Task MonitorSavedWebsitesAsync()
    {
        if (_isBusy)
            return;

        _isBusy = true;
        SetButtons(false);

        try
        {
            List<string> urls;

            await using (var db = new WebGaurdDbContext())
            {
                await PrepareDatabaseAsync(db);
                urls = await db.Websites.Select(x => x.Url).ToListAsync();
            }

            if (urls.Count == 0)
            {
                StatusText.Text = "Ready. Add a website to start monitoring.";
                return;
            }

            var alerts = new List<string>();
            var errors = new List<string>();

            foreach (var url in urls)
            {
                try
                {
                    var result = await CheckUrlAsync(new Uri(url), false);

                    if (result.StartsWith("POTENTIAL DEFACEMENT", StringComparison.Ordinal))
                        alerts.Add(url);
                    else if (result.StartsWith("WEBSITE ERROR", StringComparison.Ordinal) ||
                             result.StartsWith("WEBSITE CONNECTION ERROR", StringComparison.Ordinal) ||
                             result.StartsWith("BASELINE REVIEW REQUIRED", StringComparison.Ordinal))
                        errors.Add(url);
                }
                catch (Exception ex)
                {
                    errors.Add($"{url}: {ex.GetBaseException().Message}");
                }
            }

            StatusText.Text = alerts.Count > 0
                ? $"{alerts.Count} potential defacement alert(s) found."
                : errors.Count > 0
                    ? $"{errors.Count} website(s) need attention."
                    : $"Scan complete. {urls.Count} website(s) checked; no changes detected.";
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
            await using var db = new WebGaurdDbContext();
            await PrepareDatabaseAsync(db);

            var websites = await db.Websites
                .OrderByDescending(x => x.LastCheckedAt)
                .ToListAsync();

            var websiteUrls = websites
                .Select(x => x.Url)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var latestDetectionStates = await GetLatestDetectionStatesAsync(db, websiteUrls);
            var latestConnectivityStates = await GetLatestConnectivityStatesAsync(db, websiteUrls);

            var openAlerts = latestDetectionStates.Values.Count(x =>
                x.EventType == "PotentialDefacement" && !x.IsAcknowledged);

            var events = await db.DetectionEvents
                .OrderByDescending(x => x.DetectedAt)
                .ThenByDescending(x => x.Id)
                .Take(500)
                .ToListAsync();

            var visibleEvents = events
                .Where(x => x.EventType != "BaselineCreated" &&
                            x.EventType != "BaselineUpdated")
                .ToList();

            WebsiteCountText.Text = websites.Count.ToString();
            AlertCountText.Text = openAlerts.ToString();
            LastScanText.Text = websites.Count == 0
                ? "Not yet"
                : websites.Max(x => x.LastCheckedAt).ToLocalTime().ToString("HH:mm");

            DashboardDatabaseText.Text =
                "MariaDB connected · " + websites.Count + " saved website(s)";
            ReviewAlertsButton.IsEnabled = openAlerts > 0 && !_isBusy;

            WebsitesGrid.ItemsSource = websites.Select(site =>
            {
                latestDetectionStates.TryGetValue(site.Url, out var detectionState);
                latestConnectivityStates.TryGetValue(site.Url, out var connectivityState);

                string state;
                if (detectionState?.EventType == "PotentialDefacement")
                    state = "Potential change";
                else if (detectionState?.EventType == "BaselineRequired")
                    state = "Baseline required";
                else if (connectivityState?.EventType == "WebsiteError" ||
                         connectivityState?.EventType == "ConnectionError")
                    state = "Connection issue";
                else
                    state = "Monitoring";

                return new WebsiteRow
                {
                    Url = site.Url,
                    Status = state,
                    LastChecked = site.LastCheckedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                };
            }).ToList();

            DashboardEventsGrid.ItemsSource = visibleEvents
                .Take(8)
                .Select(ToEventRow)
                .ToList();

            AllEventsGrid.ItemsSource = visibleEvents
                .Select(ToEventRow)
                .ToList();
        }
        catch (Exception ex)
        {
            var error = ex.GetBaseException();
            DashboardDatabaseText.Text = "Dashboard data unavailable.";
            StatusText.Text = "Dashboard error: " + error.Message;
        }
    }

    private static async Task<Dictionary<string, DetectionEvent>> GetLatestDetectionStatesAsync(
        WebGaurdDbContext db, List<string> websiteUrls)
    {
        if (websiteUrls.Count == 0)
            return new Dictionary<string, DetectionEvent>(StringComparer.Ordinal);

        var states = await db.DetectionEvents
            .Where(x => websiteUrls.Contains(x.WebsiteUrl) &&
                (x.EventType == "BaselineCreated" ||
                 x.EventType == "BaselineUpdated" ||
                 x.EventType == "BaselineRequired" ||
                 x.EventType == "PotentialDefacement" ||
                 x.EventType == "WebsiteRestored"))
            .OrderByDescending(x => x.DetectedAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync();

        return states
            .GroupBy(x => x.WebsiteUrl, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
    }

    private static async Task<Dictionary<string, DetectionEvent>> GetLatestConnectivityStatesAsync(
        WebGaurdDbContext db, List<string> websiteUrls)
    {
        if (websiteUrls.Count == 0)
            return new Dictionary<string, DetectionEvent>(StringComparer.Ordinal);

        var states = await db.DetectionEvents
            .Where(x => websiteUrls.Contains(x.WebsiteUrl) &&
                (x.EventType == "WebsiteError" ||
                 x.EventType == "ConnectionError" ||
                 x.EventType == "WebsiteHealthy"))
            .OrderByDescending(x => x.DetectedAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync();

        return states
            .GroupBy(x => x.WebsiteUrl, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
    }

    private static async Task RecordConnectivityRecoveryAsync(
        WebGaurdDbContext db, string url, string currentHash)
    {
        var latestConnectivityState = await db.DetectionEvents
            .Where(x => x.WebsiteUrl == url &&
                (x.EventType == "WebsiteError" ||
                 x.EventType == "ConnectionError" ||
                 x.EventType == "WebsiteHealthy"))
            .OrderByDescending(x => x.DetectedAt)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync();

        if (latestConnectivityState is not null &&
            (latestConnectivityState.EventType == "WebsiteError" ||
             latestConnectivityState.EventType == "ConnectionError"))
        {
            await AddEventAsync(db, url, "WebsiteHealthy", "Info",
                "The website responded successfully after a previous connectivity issue.",
                latestConnectivityState.CurrentHash, currentHash);
        }
    }

    private static EventRow ToEventRow(DetectionEvent item) => new()
    {
        Type = item.EventType,
        Severity = item.Severity,
        Website = item.WebsiteUrl,
        Detected = item.DetectedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
        Details = item.Details.Length > 320 ? item.Details[..320] + "..." : item.Details,
        Review = item.IsAcknowledged ? "Reviewed" : "New"
    };


    private static async Task AddEventAsync(
        WebGaurdDbContext db, string url, string type, string severity,
        string details, string previousHash, string currentHash)
    {
        if (type == "PotentialDefacement")
        {
            var latestDetectionState = await db.DetectionEvents
                .Where(x => x.WebsiteUrl == url &&
                    (x.EventType == "BaselineCreated" ||
                     x.EventType == "BaselineUpdated" ||
                     x.EventType == "BaselineRequired" ||
                     x.EventType == "PotentialDefacement" ||
                     x.EventType == "WebsiteRestored"))
                .OrderByDescending(x => x.DetectedAt)
                .ThenByDescending(x => x.Id)
                .FirstOrDefaultAsync();

            if (latestDetectionState?.EventType == "PotentialDefacement" &&
                latestDetectionState.CurrentHash == currentHash)
                return;
        }
        else
        {
            var lastEvent = await db.DetectionEvents
                .Where(x => x.WebsiteUrl == url)
                .OrderByDescending(x => x.DetectedAt)
                .ThenByDescending(x => x.Id)
                .FirstOrDefaultAsync();

            if (lastEvent?.EventType == type && lastEvent.CurrentHash == currentHash)
                return;
        }

        db.DetectionEvents.Add(new DetectionEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            WebsiteUrl = url,
            EventType = type,
            Severity = severity,
            Details = details,
            PreviousHash = previousHash,
            CurrentHash = currentHash,
            DetectedAt = DateTime.UtcNow
        });
    }

    private static async Task PrepareDatabaseAsync(WebGaurdDbContext db)
    {
        await db.Database.EnsureCreatedAsync();

        try
        {
            await db.DetectionEvents.AnyAsync();
        }
        catch (MySqlException ex) when (ex.Number == 1146)
        {
            await db.Database.MigrateAsync();
        }
    }

    private static string HashText(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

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

        var hasOpenAlerts = int.TryParse(AlertCountText.Text, out var count) && count > 0;
        ReviewAlertsButton.IsEnabled = enabled && hasOpenAlerts;
    }
}

public class WebsiteRow
{
    public string Url { get; set; } = "";
    public string Status { get; set; } = "";
    public string LastChecked { get; set; } = "";
}

public class EventRow
{
    public string Type { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Website { get; set; } = "";
    public string Detected { get; set; } = "";
    public string Details { get; set; } = "";
    public string Review { get; set; } = "";
}

public class Website
{
    public int Id { get; set; }
    public string Url { get; set; } = "";
    public string BaselineHash { get; set; } = "";
    public DateTime BaselineCreatedAt { get; set; }
    public DateTime LastCheckedAt { get; set; }
}

public class DetectionEvent
{
    [MaxLength(32)]
    public string Id { get; set; } = "";

    [MaxLength(512)]
    public string WebsiteUrl { get; set; } = "";

    [MaxLength(64)]
    public string EventType { get; set; } = "";

    [MaxLength(16)]
    public string Severity { get; set; } = "";

    public string Details { get; set; } = "";

    [MaxLength(64)]
    public string PreviousHash { get; set; } = "";

    [MaxLength(64)]
    public string CurrentHash { get; set; } = "";

    public DateTime DetectedAt { get; set; }
    public bool IsAcknowledged { get; set; }
}

public class WebGaurdDbContext : DbContext
{
    public DbSet<Website> Websites => Set<Website>();
    public DbSet<DetectionEvent> DetectionEvents => Set<DetectionEvent>();

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        using var settings = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));

        var connectionString = settings.RootElement
            .GetProperty("ConnectionStrings")
            .GetProperty("MariaDb")
            .GetString()!;

        options.UseMySql(connectionString,
            new MariaDbServerVersion(new Version(12, 2, 2)));
    }
}

[Microsoft.EntityFrameworkCore.Infrastructure.DbContextAttribute(typeof(WebGaurdDbContext))]
[Migration("202612280001_AddDetectionEvents")]
public sealed class AddDetectionEventsMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DetectionEvents",
            columns: table => new
            {
                Id = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false),
                WebsiteUrl = table.Column<string>(type: "varchar(512)", maxLength: 512, nullable: false),
                EventType = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                Severity = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false),
                Details = table.Column<string>(type: "longtext", nullable: false),
                PreviousHash = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                CurrentHash = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                DetectedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                IsAcknowledged = table.Column<bool>(type: "tinyint(1)", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_DetectionEvents", x => x.Id));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "DetectionEvents");
    }
}
