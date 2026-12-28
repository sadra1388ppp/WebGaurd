using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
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

    public MainWindow()
    {
        InitializeComponent();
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
            StatusText.Text = "Enter a valid HTTP or HTTPS URL. Localhost is not supported.";
            return;
        }

        CheckButton.IsEnabled = false;
        UpdateBaselineButton.IsEnabled = false;
        StatusText.Text = "Checking website...";

        try
        {
            using var response = await Http.GetAsync(uri);
            var location = response.Headers.Location?.ToString() ?? "";
            var responseInfo = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

            if (location.Length > 0)
                responseInfo += $" | Redirect: {location}";

            await using var db = new WebGaurdDbContext();
            await db.Database.EnsureCreatedAsync();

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

                StatusText.Text = $"WEBSITE ERROR: {responseInfo}. Baseline was not changed.";
                return;
            }

            var body = await response.Content.ReadAsStringAsync();
            var normalizedBody = Regex.Replace(body, @"\s+", " ").Trim();
            var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            var page = $"{(int)response.StatusCode}|{location}|{contentType}|{normalizedBody}";
            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(page)));

            if (website is null)
            {
                db.Websites.Add(new Website
                {
                    Url = uri.AbsoluteUri,
                    BaselineHash = hash,
                    BaselineCreatedAt = now,
                    LastCheckedAt = now
                });

                StatusText.Text = $"Baseline saved. {responseInfo}";
            }
            else if (updateBaseline)
            {
                website.BaselineHash = hash;
                website.BaselineCreatedAt = now;
                website.LastCheckedAt = now;
                StatusText.Text = $"Baseline updated. {responseInfo}";
            }
            else if (website.BaselineHash == hash)
            {
                website.LastCheckedAt = now;
                StatusText.Text = $"No change detected. {responseInfo}";
            }
            else
            {
                website.LastCheckedAt = now;
                StatusText.Text =
                    $"POTENTIAL DEFACEMENT: The website differs from its approved baseline. Review it before updating the baseline. {responseInfo}";
            }

            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error: {ex.Message}";
        }
        finally
        {
            CheckButton.IsEnabled = true;
            UpdateBaselineButton.IsEnabled = true;
        }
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
