using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using MySqlConnector;

namespace WebGaurd.Desktop;

public sealed class Backend
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 5 * 1024 * 1024
    };

    static Backend()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("WebGaurd/1.0");
    }

    public static bool TryCreateWebsiteUri(string value, out Uri uri)
    {
        if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) &&
            !parsed.IsLoopback &&
            string.IsNullOrEmpty(parsed.UserInfo) &&
            parsed.AbsoluteUri.Length <= 512)
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    public async Task<DatabaseInfo> InitializeDatabaseAsync()
    {
        await using var db = new WebGaurdDbContext();
        await PrepareDatabaseAsync(db);
        await db.Database.OpenConnectionAsync();

        var connection = db.Database.GetDbConnection();
        var databaseName = $"{connection.DataSource}/{connection.Database}";
        var websiteCount = await db.Websites.CountAsync();

        await db.Database.CloseConnectionAsync();

        return new DatabaseInfo
        {
            DatabaseName = databaseName,
            WebsiteCount = websiteCount
        };
    }

    public async Task<string> AddWebsiteAsync(Uri uri)
    {
        await using (var db = new WebGaurdDbContext())
        {
            if (await db.Websites.AnyAsync(x => x.Url == uri.AbsoluteUri))
                return "This website is already in your monitoring list.";
        }

        return await CheckUrlAsync(uri, false);
    }

    public async Task<string> CheckWebsiteAsync(Uri uri, bool updateBaseline)
    {
        return await CheckUrlAsync(uri, updateBaseline);
    }

    public async Task RemoveWebsiteAsync(string url)
    {
        await using var db = new WebGaurdDbContext();

        await db.DetectionEvents
            .Where(x => x.WebsiteUrl == url)
            .ExecuteDeleteAsync();

        await db.Websites
            .Where(x => x.Url == url)
            .ExecuteDeleteAsync();
    }

    public async Task<int> ClearHistoryAsync()
    {
        await using var db = new WebGaurdDbContext();
        return await db.DetectionEvents.ExecuteDeleteAsync();
    }

    public async Task<string> MonitorSavedWebsitesAsync()
    {
        List<string> urls;

        await using (var db = new WebGaurdDbContext())
        {
            await PrepareDatabaseAsync(db);
            urls = await db.Websites.Select(x => x.Url).ToListAsync();
        }

        if (urls.Count == 0)
            return "Ready. Add a website to start monitoring.";

        int alertCount = 0;
        int errorCount = 0;

        foreach (var url in urls)
        {
            try
            {
                var result = await CheckUrlAsync(new Uri(url), false);

                if (result.StartsWith("WEBSITE CHANGED", StringComparison.Ordinal))
                {
                    alertCount++;
                }
                else if (result.StartsWith("WEBSITE ERROR", StringComparison.Ordinal) ||
                         result.StartsWith("WEBSITE CONNECTION ERROR", StringComparison.Ordinal) ||
                         result.StartsWith("BASELINE REVIEW REQUIRED", StringComparison.Ordinal))
                {
                    errorCount++;
                }
            }
            catch
            {
                errorCount++;
            }
        }

        if (alertCount > 0)
            return $"{alertCount} website(s) have detected changes.";

        if (errorCount > 0)
            return $"{errorCount} website(s) need attention.";

        return $"Scan complete. {urls.Count} website(s) checked; no changes detected.";
    }

        public async Task<DashboardSnapshot> GetDashboardSnapshotAsync()
    {
        await using var db = new WebGaurdDbContext();

        var websites = await db.Websites
            .OrderByDescending(x => x.LastCheckedAt)
            .ToListAsync();

        var websiteUrls = websites.Select(x => x.Url).Distinct().ToList();

        // Get the latest detection and connection events for each website.
        var statusEvents = await db.DetectionEvents
            .Where(x => websiteUrls.Contains(x.WebsiteUrl) &&
                (x.EventType == "BaselineCreated" ||
                 x.EventType == "BaselineUpdated" ||
                 x.EventType == "BaselineRequired" ||
                 x.EventType == "PotentialDefacement" ||
                 x.EventType == "WebsiteRestored" ||
                 x.EventType == "WebsiteError" ||
                 x.EventType == "ConnectionError" ||
                 x.EventType == "WebsiteHealthy"))
            .OrderByDescending(x => x.DetectedAt)
            .ThenByDescending(x => x.Id)
            .Select(x => new
            {
                x.WebsiteUrl,
                x.EventType,
                x.DetectedAt
            })
            .ToListAsync();

        var latestDetectionStates = new Dictionary<string, string>();
        var latestConnectivityStates = new Dictionary<string, string>();
        var lastChanges = new Dictionary<string, DateTime>();

        foreach (var item in statusEvents)
        {
            if (item.EventType == "BaselineCreated" ||
                item.EventType == "BaselineUpdated" ||
                item.EventType == "BaselineRequired" ||
                item.EventType == "PotentialDefacement" ||
                item.EventType == "WebsiteRestored")
            {
                if (!latestDetectionStates.ContainsKey(item.WebsiteUrl))
                    latestDetectionStates.Add(item.WebsiteUrl, item.EventType);
            }

            if (item.EventType == "WebsiteError" ||
                item.EventType == "ConnectionError" ||
                item.EventType == "WebsiteHealthy")
            {
                if (!latestConnectivityStates.ContainsKey(item.WebsiteUrl))
                    latestConnectivityStates.Add(item.WebsiteUrl, item.EventType);
            }

            if (item.EventType == "PotentialDefacement" &&
                !lastChanges.ContainsKey(item.WebsiteUrl))
            {
                lastChanges.Add(item.WebsiteUrl, item.DetectedAt);
            }
        }

        int changedSites = latestDetectionStates.Values.Count(
            x => x == "PotentialDefacement");

        var events = await db.DetectionEvents
            .OrderByDescending(x => x.DetectedAt)
            .ThenByDescending(x => x.Id)
            .Take(500)
            .Select(x => new DetectionEvent
            {
                WebsiteUrl = x.WebsiteUrl,
                EventType = x.EventType,
                DetectedAt = x.DetectedAt
            })
            .ToListAsync();

        var visibleEvents = events
            .Where(x => x.EventType != "BaselineCreated" &&
                        x.EventType != "BaselineUpdated")
            .ToList();

        var websiteRows = new List<WebsiteRow>();

        foreach (var site in websites)
        {
            string state = "Monitoring";

            if (latestDetectionStates.TryGetValue(site.Url, out var detectionState))
            {
                if (detectionState == "PotentialDefacement")
                    state = "Potential change";
                else if (detectionState == "BaselineRequired")
                    state = "Baseline required";
            }

            if (state == "Monitoring" &&
                latestConnectivityStates.TryGetValue(site.Url, out var connectionState))
            {
                if (connectionState == "WebsiteError" ||
                    connectionState == "ConnectionError")
                {
                    state = "Connection issue";
                }
            }

            string lastChange = "No changes";

            if (lastChanges.TryGetValue(site.Url, out var changedAt))
                lastChange = changedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

            websiteRows.Add(new WebsiteRow
            {
                Url = site.Url,
                Status = state,
                LastChecked = site.LastCheckedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                LastChange = lastChange
            });
        }

        return new DashboardSnapshot
        {
            WebsiteCount = websites.Count,
            AlertCount = changedSites,
            LastScan = websites.Count == 0
                ? "Not yet"
                : websites.Max(x => x.LastCheckedAt).ToLocalTime().ToString("HH:mm"),
            DatabaseStatus = $"MariaDB connected · {websites.Count} saved website(s)",
            Websites = websiteRows,
            RecentEvents = visibleEvents.Take(8).Select(ToEventRow).ToList(),
            Events = visibleEvents.Select(ToEventRow).ToList()
        };
    }

        private async Task<string> CheckUrlAsync(Uri uri, bool updateBaseline)
    {
        await using var db = new WebGaurdDbContext();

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
                    "Website monitoring started.", "", pageHash);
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
                    "Approved baseline updated.", oldHash, pageHash);
                await db.SaveChangesAsync();
                return $"Baseline updated and approved. {responseInfo}";
            }

            if (string.IsNullOrWhiteSpace(website.BaselineHash))
            {
                await AddEventAsync(db, uri.AbsoluteUri, "BaselineRequired", "Warning",
                    "An approved baseline is required for this website.",
                    "", pageHash);
                await db.SaveChangesAsync();
                return "BASELINE REVIEW REQUIRED: Review the website and approve its baseline.";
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
                    .Select(x => new { x.EventType, x.CurrentHash })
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

            await AddEventAsync(db, uri.AbsoluteUri, "PotentialDefacement", "High",
                "Website content changed.", website.BaselineHash, pageHash);
            await db.SaveChangesAsync();

            return "WEBSITE CHANGED: Content differs from the approved baseline.";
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
            .Select(x => new { x.EventType, x.CurrentHash })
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

    private static EventRow ToEventRow(DetectionEvent item)
    {
        string type = "Monitoring event";

        if (item.EventType == "PotentialDefacement")
            type = "Website changed";
        else if (item.EventType == "WebsiteRestored")
            type = "Website restored";
        else if (item.EventType == "WebsiteError" ||
                 item.EventType == "ConnectionError")
            type = "Connection problem";
        else if (item.EventType == "WebsiteHealthy")
            type = "Connection restored";
        else if (item.EventType == "BaselineRequired")
            type = "Baseline approval required";

        return new EventRow
        {
            Type = type,
            Website = item.WebsiteUrl,
            Detected = item.DetectedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        };
    }

        private static async Task AddEventAsync(
        WebGaurdDbContext db, string url, string type, string severity,
        string details, string previousHash, string currentHash)
    {
        var events = db.DetectionEvents.Where(x => x.WebsiteUrl == url);

        // For a possible defacement, compare only with the latest detection state.
        if (type == "PotentialDefacement")
        {
            events = events.Where(x =>
                x.EventType == "BaselineCreated" ||
                x.EventType == "BaselineUpdated" ||
                x.EventType == "BaselineRequired" ||
                x.EventType == "PotentialDefacement" ||
                x.EventType == "WebsiteRestored");
        }

        var lastEvent = await events
            .OrderByDescending(x => x.DetectedAt)
            .ThenByDescending(x => x.Id)
            .Select(x => new { x.EventType, x.CurrentHash })
            .FirstOrDefaultAsync();

        if (lastEvent?.EventType == type && lastEvent.CurrentHash == currentHash)
            return;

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

    private static string HashText(string value)
    {
        byte[] textBytes = Encoding.UTF8.GetBytes(value);
        byte[] hashBytes = SHA256.HashData(textBytes);

        return Convert.ToHexString(hashBytes);
    }

    }

public sealed class DatabaseInfo
{
    public string DatabaseName { get; set; } = "";
    public int WebsiteCount { get; set; }
}

public sealed class DashboardSnapshot
{
    public int WebsiteCount { get; set; }
    public int AlertCount { get; set; }
    public string LastScan { get; set; } = "";
    public string DatabaseStatus { get; set; } = "";
    public List<WebsiteRow> Websites { get; set; } = [];
    public List<EventRow> RecentEvents { get; set; } = [];
    public List<EventRow> Events { get; set; } = [];
}

public class WebsiteRow
{
    public string Url { get; set; } = "";
    public string Status { get; set; } = "";
    public string LastChecked { get; set; } = "";
    public string LastChange { get; set; } = "";
}

public class EventRow
{
    public string Type { get; set; } = "";
    public string Website { get; set; } = "";
    public string Detected { get; set; } = "";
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