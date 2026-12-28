# WebGaurd

A small WPF website integrity and potential-defacement detector.

## Features

- Add a website by entering its HTTP or HTTPS URL and selecting **Check Website**.
- The first successful check stores an approved SHA-256 baseline in MariaDB.
- Later checks compare HTTP status, redirect location, content type, page title, and normalized response body.
- Unexpected changes create a **PotentialDefacement** event.
- Connection failures and HTTP errors are recorded separately and do not replace the baseline.
- Repeated checks of the same unchanged alert do not create duplicate events.
- A website returning to its approved baseline creates a restoration event.
- **Update Baseline** explicitly approves the current website state.
- All saved websites are checked every five minutes while the app is open.
- **View Events** displays recent events and lets the user mark them as reviewed.
- Database access uses EF Core and LINQ; no handwritten SQL or raw SQL is used.

## MariaDB setup

Create an empty database named `webgaurd` in HeidiSQL. Edit `WebGaurd.Desktop/appsettings.json` with the same host, port, username, and password used by HeidiSQL.

On first use, EF Core creates the tables. If the existing database already contains the earlier `Websites` table, WebGaurd applies a small EF Core migration defined inside `MainWindow.xaml.cs` to add `DetectionEvents`. Existing website baselines are preserved.

## Run

```powershell
dotnet restore
dotnet run --project .\WebGaurd.Desktop\WebGaurd.Desktop.csproj
```

## Important limitations

This is a lightweight HTTP-response integrity monitor, not proof that a change was malicious. Normal page updates can trigger alerts. It does not execute browser JavaScript, inspect server-side files, or prove who made a change. Redirects are recorded but not followed. Monitoring runs every five minutes only while WebGaurd is open. Only monitor websites you own or are authorized to monitor.
