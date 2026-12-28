# WebGaurd

A small WPF website defacement-change detector.

## What it does

- Enter a website URL and click **Check Website**.
- The first successful check saves a SHA-256 fingerprint as the approved baseline.
- Later checks compare the HTTP status, redirect location, content type, and normalized response body with that baseline.
- Whitespace is normalized to reduce formatting-only differences.
- HTTP errors (400 and above) are reported separately and never replace the baseline.
- A different response is reported as **POTENTIAL DEFACEMENT**.
- **Update Baseline** replaces the saved fingerprint only when you choose to approve the current website state.
- Every website that has been checked once is saved in MariaDB.
- While WebGaurd is open, it automatically checks all saved websites every five minutes.
- The same baseline is kept until you explicitly update it. A changed website therefore continues to trigger an alert.

A detected change is not proof of an attack. Normal content updates can also trigger a warning. WebGaurd checks the HTTP response; it does not run JavaScript like a browser. Redirects are recorded but not followed. Only monitor websites you own or are authorized to monitor.

## Requirements

- .NET 10 SDK
- MariaDB

## Configure MariaDB

Create an empty database named `webgaurd` in HeidiSQL. Then edit `WebGaurd.Desktop/appsettings.json` and use the exact same host, port, username, and password as your working HeidiSQL session. The default configuration targets local MariaDB at `127.0.0.1:3306`, disables SSL for this local connection, disables connection pooling, and uses a 5-second connection timeout. Entity Framework Core creates the table when the app first connects.

## Run

From the repository folder:

```powershell
dotnet run --project .\WebGaurd.Desktop\WebGaurd.Desktop.csproj
```

## Database approach

All database access uses Entity Framework Core and LINQ. There are no hand-written SQL queries or raw SQL strings.

## MariaDB startup check

When the app opens, it creates the database schema if needed, opens a real MariaDB connection, and reads the number of saved websites. The status area displays the connected server/database and count. If the connection or `Websites` table fails, WebGaurd displays the detailed error in the status area and an error dialog.
