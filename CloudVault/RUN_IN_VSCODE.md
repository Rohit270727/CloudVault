# Run CloudVault in VS Code (5 minutes)

**Prerequisites:** [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), VS Code with the *C# Dev Kit* extension (VS Code will suggest it), and SQL Server LocalDB (Windows; installed with Visual Studio / SQL Server Express LocalDB).
On Mac/Linux, run SQL Server in Docker and change `ConnectionStrings:Default` in `appsettings.json`.

1. Unzip, then in VS Code: **File > Open Folder...** and choose the `CloudVault` folder.
2. Open a terminal (Ctrl+`) and run, one line at a time:

       dotnet tool install --global dotnet-ef
       dotnet restore
       dotnet test CloudVault.Tests
       dotnet ef migrations add InitialCreate
       dotnet user-secrets set "SeedAdmin:Password" "Admin@12345"

3. Press **F5** (or run `dotnet run`). The browser opens at https://localhost:5001.
   If the browser warns about the certificate, run `dotnet dev-certs https --trust` once.
4. Log in as **admin@cloudvault.local / Admin@12345**.

Email links (confirm account, reset password) are printed in the terminal, not emailed.
The 5-minute demo script for your teacher is in `FIRST_RUN.md`. Project overview: `README.md`.
