using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
        Timeout = TimeSpan.FromSeconds(15)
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
            var body = await response.Content.ReadAsStringAsync();
            var location = response.Headers.Location?.ToString() ?? "";
            var content = $"{(int)response.StatusCode}|{location}|{body}";
            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(content)));

            await using var db = new WebGaurdDbContext();
            await db.Database.EnsureCreatedAsync();

            var website = await db.Websites.SingleOrDefaultAsync(
                x => x.Url == uri.AbsoluteUri);

            var now = DateTime.UtcNow;
            var responseInfo = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

            if (location.Length > 0)
                responseInfo += $" | Redirect: {location}";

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
                    $"CHANGE DETECTED. Review the website before updating its baseline. {responseInfo}";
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
