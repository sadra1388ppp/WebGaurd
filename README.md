# WebGaurd

A tiny WPF website defacement-change detector.

## What it does

- Enter a website URL and click **Check Website**.
- The first successful check saves a SHA-256 fingerprint as the approved baseline.
- Later checks compare the current HTTP response and normalized page content with that baseline.
- Whitespace is normalized to reduce simple formatting-only changes.
- HTTP errors (400 and above) are reported separately and never replace the baseline.
- A different response is reported as **POTENTIAL DEFACEMENT**.
- **Update Baseline** replaces the saved fingerprint only when you choose to approve the current website state.
- The baseline is stored in MariaDB.

A detected change is not proof of an attack. Normal content updates can also trigger a warning. The app checks one URL when you press the button; it does not monitor in the background. Only monitor websites you own or are authorized to monitor.

## Requirements

- .NET 10 SDK
- MariaDB

## Configure MariaDB

Create an empty database named `webgaurd` in HeidiSQL. Then edit `WebGaurd.Desktop/appsettings.json` and set the MariaDB username and password in its connection string. Entity Framework Core creates the table when the app first connects.

## Run

From the repository folder:

```powershell
dotnet run --project .\WebGaurd.Desktop\WebGaurd.Desktop.csproj
```

## Database approach

All database access uses Entity Framework Core and LINQ. There are no hand-written SQL queries or raw SQL strings.
