# WebGaurd

A lightweight WPF website integrity and potential-defacement detector.

## Features

- Add a website by entering its HTTP or HTTPS URL and selecting **Check Website**.
- The first successful check saves an approved SHA-256 baseline in MariaDB.
- Page text is extracted from HTML; scripts, styles, comments, and markup are removed before comparison.
- WebGaurd stores the approved page text in the existing DetectionEvents table so it can report removed and added text on later checks.
- It compares HTTP status, redirect location, content type, and normalized page text.
- Unexpected changes create a **PotentialDefacement** event with a short before/after text summary.
- Connection failures and HTTP errors are recorded separately and do not replace the baseline.
- Repeated checks of the same unchanged alert do not create duplicate events.
- A website returning to its approved baseline creates a restoration event.
- **Approve Baseline** explicitly accepts the current page as the new reference.
- **Scan All** checks every saved website immediately.
- All saved websites are checked every five minutes while the app is open.
- The dashboard displays monitored websites, current status, open alerts, and recent events.
- **Review Alerts** marks outstanding defacement alerts as reviewed.
- Database access uses EF Core and LINQ; no handwritten SQL or raw SQL is used.
- Backend logic remains in the existing `MainWindow.xaml.cs`; no project files were added.

## MariaDB setup

Create an empty database named `webgaurd` in HeidiSQL. Set the same host, port, username, and password in `WebGaurd.Desktop/appsettings.json`.

WebGaurd creates the original tables on a new database. If the existing database has the older `Websites` table but not `DetectionEvents`, it applies the small EF Core migration in `MainWindow.xaml.cs`. Existing website rows are preserved.

## Run

```powershell
git pull origin main
dotnet clean .\WebGaurd.sln
dotnet restore .\WebGaurd.sln
dotnet run --project .\WebGaurd.Desktop\WebGaurd.Desktop.csproj
```

## Important limitations

This is a lightweight HTTP-response integrity monitor, not proof that a change was malicious. Normal page updates can trigger alerts. It does not execute browser JavaScript, inspect server-side files, or prove who made a change. Redirects are recorded but not followed. Text comparison is limited to the first 60,000 extracted characters. Monitoring runs every five minutes only while WebGaurd is open. Only monitor websites you own or are authorized to monitor.
