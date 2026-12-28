using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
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

    public MainWindow()
    {
        InitializeComponent();
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("WebGaurd/1.0");
        Closed += (_, _) => _monitorTimer.Stop();
        _monitorTimer.Tick += async (_, _) => await MonitorSavedWebsitesAsync();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Connecting to MariaDB...";

        try
        {
            await using var db = new WebGaurdDbContext();
            await PrepareDatabaseAsync(db);
            await db.Database.OpenConnectionAsync();

            var connection = db.Database.GetDbConnection();
            var database = $"{connection.DataSource}/{connection.Database}";
            var count = await db.Websites.CountAsync();

            await db.Database.CloseConnectionAsync();

            StatusText.Text = $"Connected to {database}. {count} website(s) saved.";
            _monitorTimer.Start();

            if (count > 0)
                await MonitorSavedWebsitesAsync();
        }
        catch (Exception ex)
        {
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

    private async void Events_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await using var db = new WebGaurdDbContext();
            await PrepareDatabaseAsync(db);

            var events = await db.DetectionEvents
                .OrderByDescending(x => x.DetectedAt)
                .Take(15)
                .ToListAsync();

            if (events.Count == 0)
            {
                MessageBox.Show("No detection events have been recorded yet.",
                    "WebGaurd Events", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var message = string.Join(Environment.NewLine + Environment.NewLine,
                events.Select(x =>
                    $"[{(x.IsAcknowledged ? "Reviewed" : "NEW")}] {x.Severity} - {x.EventType}\n" +
                    $"{x.WebsiteUrl}\n{x.DetectedAt.ToLocalTime():g}\n{x.Details}"));

            var answer = MessageBox.Show(
                message + Environment.NewLine + Environment.NewLine +
                "Mark these events as reviewed?",
                "Recent WebGaurd Events",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);

            if (answer == MessageBoxResult.Yes)
            {
                foreach (var item in events)
                    item.IsAcknowledged = true;

                await db.SaveChangesAsync();
                StatusText.Text = $"{events.Count} event(s) marked as reviewed.";
            }
        }
        catch (Exception ex)
        {
            ShowError("EVENT HISTORY ERROR", ex);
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
        }
    }

    private async Task<string> CheckUrlAsync(Uri uri, bool updateBaseline)
    {
        await using var db = new WebGaurdDbContext();
        await PrepareDatabaseAsync(db);

        var website = await db.Websites.SingleOrDefaultAsync(
            x => x.Url == uri.AbsoluteUri);

        HttpResponseMessage response;

        try
        {
            response = await Http.GetAsync(uri);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            var now = DateTime.UtcNow;

            if (website is not null)
            {
                website.LastCheckedAt = now;
                await AddEventAsync(db, uri.AbsoluteUri, "ConnectionError", "Warning",
                    ex.GetBaseException().Message, website.BaselineHash,
                    HashText(ex.GetBaseException().Message));
                await db.SaveChangesAsync();
            }

            return $"WEBSITE CONNECTION ERROR: {ex.GetBaseException().Message}";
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

                return $"WEBSITE ERROR: {responseInfo}. Baseline was not changed.";
            }

            var body = await response.Content.ReadAsStringAsync();
            var normalizedBody = Regex.Replace(body, @"\s+", " ").Trim();
            var titleMatch = Regex.Match(body, @"<title\b[^>]*>(.*?)</title>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var title = titleMatch.Success
                ? Regex.Replace(WebUtility.HtmlDecode(titleMatch.Groups[1].Value), @"\s+", " ").Trim()
                : "(no page title)";
            var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            var page = $"{(int)response.StatusCode}|{location}|{contentType}|{title}|{normalizedBody}";
            var hash = HashText(page);

            if (website is null)
            {
                db.Websites.Add(new Website
                {
                    Url = uri.AbsoluteUri,
                    BaselineHash = hash,
                    BaselineCreatedAt = now,
                    LastCheckedAt = now
                });

                await db.SaveChangesAsync();
                return $"Baseline saved. {responseInfo}";
            }

            website.LastCheckedAt = now;

            if (updateBaseline)
            {
                var oldHash = website.BaselineHash;
                website.BaselineHash = hash;
                website.BaselineCreatedAt = now;

                await AddEventAsync(db, uri.AbsoluteUri, "BaselineUpdated", "Info",
                    $"The approved baseline was updated. Page title: {title}",
                    oldHash, hash);

                await db.SaveChangesAsync();
                return $"Baseline updated. {responseInfo}";
            }

            if (website.BaselineHash == hash)
            {
                var lastEvent = await db.DetectionEvents
                    .Where(x => x.WebsiteUrl == uri.AbsoluteUri)
                    .OrderByDescending(x => x.DetectedAt)
                    .FirstOrDefaultAsync();

                if (lastEvent?.EventType == "PotentialDefacement")
                {
                    await AddEventAsync(db, uri.AbsoluteUri, "WebsiteRestored", "Info",
                        "The website matches its approved baseline again.",
                        lastEvent.CurrentHash, hash);
                }

                await db.SaveChangesAsync();
                return $"No change detected. {responseInfo}";
            }

            await AddEventAsync(db, uri.AbsoluteUri, "PotentialDefacement", "High",
                $"Website content or response changed. Page title: {title}. {responseInfo}",
                website.BaselineHash, hash);

            await db.SaveChangesAsync();
            return $"POTENTIAL DEFACEMENT: Website content or response changed. Page title: {title}. Review it before updating the baseline.";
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
            List<string> urls;

            await using (var db = new WebGaurdDbContext())
            {
                await PrepareDatabaseAsync(db);
                urls = await db.Websites.Select(x => x.Url).ToListAsync();
            }

            if (urls.Count == 0)
            {
                StatusText.Text = "Ready. Enter a website and click Check Website to save its baseline.";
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
                        alerts.Add(result);
                    else if (result.StartsWith("WEBSITE ERROR", StringComparison.Ordinal) ||
                             result.StartsWith("WEBSITE CONNECTION ERROR", StringComparison.Ordinal))
                        errors.Add(result);
                }
                catch (Exception ex)
                {
                    errors.Add($"{url}: {ex.GetBaseException().Message}");
                }
            }

            if (alerts.Count > 0)
                StatusText.Text = $"{alerts.Count} potential defacement alert(s). {alerts[0]}";
            else if (errors.Count > 0)
                StatusText.Text = $"{errors.Count} website error(s). {errors[0]}";
            else
                StatusText.Text = $"Monitoring complete. {urls.Count} website(s) checked. No changes detected.";
        }
        catch (Exception ex)
        {
            ShowError("MONITORING ERROR", ex);
        }
        finally
        {
            _isBusy = false;
            SetButtons(true);
        }
    }

    private static async Task AddEventAsync(
        WebGaurdDbContext db, string url, string type, string severity,
        string details, string previousHash, string currentHash)
    {
        var lastEvent = await db.DetectionEvents
            .Where(x => x.WebsiteUrl == url)
            .OrderByDescending(x => x.DetectedAt)
            .FirstOrDefaultAsync();

        if (lastEvent?.EventType == type && lastEvent.CurrentHash == currentHash)
            return;

        db.DetectionEvents.Add(new DetectionEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            WebsiteUrl = url,
            EventType = type,
            Severity = severity,
            Details = details.Length > 2000 ? details[..2000] : details,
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
        MessageBox.Show(StatusText.Text, "WebGaurd", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void SetButtons(bool enabled)
    {
        CheckButton.IsEnabled = enabled;
        UpdateBaselineButton.IsEnabled = enabled;
        EventsButton.IsEnabled = enabled;
    }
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

[DbContext(typeof(WebGaurdDbContext))]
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
