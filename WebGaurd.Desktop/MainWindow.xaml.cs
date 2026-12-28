using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using Microsoft.EntityFrameworkCore;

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
            string database;
            int websiteCount;

            await using (var db = new WebGaurdDbContext())
            {
                await db.Database.EnsureCreatedAsync();
                await db.Database.OpenConnectionAsync();

                var connection = db.Database.GetDbConnection();
                database = $"{connection.DataSource}/{connection.Database}";
                websiteCount = await db.Websites.CountAsync();

                await db.Database.CloseConnectionAsync();
            }

            StatusText.Text = $"MariaDB connected: {database}. {websiteCount} website(s) saved.";
            _monitorTimer.Start();

            if (websiteCount > 0)
                await MonitorSavedWebsitesAsync();
        }
        catch (Exception ex)
        {
            var error = ex.GetBaseException();
            StatusText.Text = $"DATABASE ERROR ({error.GetType().Name}): {error.Message}";
            MessageBox.Show(StatusText.Text, "WebGaurd - MariaDB Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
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

    private async Task CheckWebsiteAsync(bool updateBaseline)
    {
        if (!Uri.TryCreate(UrlBox.Text.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.IsLoopback || !string.IsNullOrEmpty(uri.UserInfo))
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
            var error = ex.GetBaseException();
            StatusText.Text = $"Check failed ({error.GetType().Name}): {error.Message}";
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
        await db.Database.EnsureCreatedAsync();

        using var response = await Http.GetAsync(uri);
        var location = response.Headers.Location?.ToString() ?? "";
        var responseInfo = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

        if (location.Length > 0)
            responseInfo += $" | Redirect: {location}";

        var website = await db.Websites.SingleOrDefaultAsync(
            x => x.Url == uri.AbsoluteUri);

        var now = DateTime.UtcNow;

        if ((int)response.StatusCode >= 400)
        {
            if (website is not null)
            {
                website.LastCheckedAt = now;
                await db.SaveChangesAsync();
            }

            return $"WEBSITE ERROR: {responseInfo}. The baseline was not changed.";
        }

        var body = await response.Content.ReadAsStringAsync();
        var normalizedBody = Regex.Replace(body, @"\s+", " ").Trim();
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        var page = $"{(int)response.StatusCode}|{location}|{contentType}|{normalizedBody}";
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(page)));

        string result;

        if (website is null)
        {
            db.Websites.Add(new Website
            {
                Url = uri.AbsoluteUri,
                BaselineHash = hash,
                BaselineCreatedAt = now,
                LastCheckedAt = now
            });

            result = $"Baseline saved. {responseInfo}";
        }
        else if (updateBaseline)
        {
            website.BaselineHash = hash;
            website.BaselineCreatedAt = now;
            website.LastCheckedAt = now;
            result = $"Baseline updated. {responseInfo}";
        }
        else if (website.BaselineHash == hash)
        {
            website.LastCheckedAt = now;
            result = $"No change detected. {responseInfo}";
        }
        else
        {
            website.LastCheckedAt = now;
            result = $"POTENTIAL DEFACEMENT: Website content or response changed. Review it before updating the baseline. {responseInfo}";
        }

        await db.SaveChangesAsync();
        return result;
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
                await db.Database.EnsureCreatedAsync();
                urls = await db.Websites
                    .Select(x => x.Url)
                    .ToListAsync();
            }

            if (urls.Count == 0)
            {
                await using var db = new WebGaurdDbContext();
                var databaseName = db.Database.GetDbConnection().Database;
                StatusText.Text = $"MariaDB connected: {databaseName}. No websites saved yet. Enter a URL and click Check Website.";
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
                    else if (result.StartsWith("WEBSITE ERROR", StringComparison.Ordinal))
                        errors.Add(result);
                }
                catch (Exception ex)
                {
                    errors.Add($"{url}: {ex.Message}");
                }
            }

            if (alerts.Count > 0)
                StatusText.Text = $"{alerts.Count} POTENTIAL DEFACEMENT alert(s). {alerts[0]}";
            else if (errors.Count > 0)
                StatusText.Text = $"Monitoring completed with {errors.Count} website error(s). {errors[0]}";
            else
                StatusText.Text = $"Automatic check complete. {urls.Count} website(s) checked. No changes detected.";
        }
        catch (Exception ex)
        {
            var error = ex.GetBaseException();
            StatusText.Text = $"MariaDB / monitoring error ({error.GetType().Name}): {error.Message}";
        }
        finally
        {
            _isBusy = false;
            SetButtons(true);
        }
    }

    private void SetButtons(bool enabled)
    {
        CheckButton.IsEnabled = enabled;
        UpdateBaselineButton.IsEnabled = enabled;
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

public class WebGaurdDbContext : DbContext
{
    public DbSet<Website> Websites => Set<Website>();

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        using var settings = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));

        var connectionString = settings.RootElement
            .GetProperty("ConnectionStrings")
            .GetProperty("MariaDb")
            .GetString()!;

        options.UseMySql(
            connectionString,
            new MariaDbServerVersion(new Version(12, 2, 2)));
    }
}
