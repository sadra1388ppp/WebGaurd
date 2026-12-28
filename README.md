# WebGaurd

A tiny WPF website-change detector.

## What it does

- Enter a website URL and click **Check Website**.
- The first check saves the website's SHA-256 fingerprint as its baseline.
- Later checks compare the current fingerprint with that baseline.
- **Update Baseline** replaces the saved fingerprint only when you choose to approve the current website state.
- The baseline is stored in MariaDB.

This is a simple change detector, not proof that a change was an attack. Normal page updates can also change the fingerprint. Only monitor websites you own or are authorized to monitor.

## Requirements

- .NET 10 SDK
- MariaDB

## Configure MariaDB

Edit `WebGaurd.Desktop/appsettings.json` and set the MariaDB connection string for your local server. Create an empty database named `webgaurd` in HeidiSQL. Then edit the connection string in `WebGaurd.Desktop/appsettings.json` for your MariaDB username and password. Entity Framework Core creates the table when the app first connects.

## Run

From the repository folder:

```powershell
dotnet run --project .\WebGaurd.Desktop\WebGaurd.Desktop.csproj
```

## Database approach

All database access uses Entity Framework Core and LINQ. The project contains no hand-written SQL queries or raw SQL strings.

## First-version limits

- It checks one URL at a time, when you press the button; there is no background scheduler.
- It fingerprints the returned HTTP response (status, redirect location, and response body).
- Automatic redirects are not followed; the response and redirect location are included in the fingerprint.
- Dynamic pages may produce change alerts during normal updates.
- The app must remain open while you perform checks.