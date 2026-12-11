# Deploying CloudVault to Azure

Resources: Resource Group, App Service (Linux, .NET 8), Azure SQL Database, Storage Account (Blob).
Replace the names in angle brackets. Run in Azure Cloud Shell or any shell with the Azure CLI.

## 1. Create the resources

    az group create -n cloudvault-rg -l centralindia
    az sql server create -g cloudvault-rg -n <sqlserver> -u <sqladmin> -p '<strong password>'
    az sql db create -g cloudvault-rg -s <sqlserver> -n cloudvault --service-objective S0
    az sql server firewall-rule create -g cloudvault-rg -s <sqlserver> -n AllowAzure --start-ip-address 0.0.0.0 --end-ip-address 0.0.0.0
    az storage account create -g cloudvault-rg -n <storageacct> --sku Standard_LRS --allow-blob-public-access false
    az appservice plan create -g cloudvault-rg -n cloudvault-plan --is-linux --sku B1
    az webapp create -g cloudvault-rg -p cloudvault-plan -n <webapp> --runtime "DOTNETCORE:8.0"

## 2. Configure the app

Secrets live in App Service settings, never in the repository.

    az webapp config appsettings set -g cloudvault-rg -n <webapp> --settings \
      Storage__Provider=Azure \
      Storage__AzureConnectionString='<storage connection string>' \
      Storage__AzureContainer=cloudvault-docs \
      SeedAdmin__Email=<admin email> \
      SeedAdmin__Password='<strong password>' \
      App__BaseUrl=https://<webapp>.azurewebsites.net \
      Email__Host=<smtp host> Email__Port=587 Email__User=<smtp user> Email__Password='<smtp password>' \
      Email__From=no-reply@<yourdomain>
    az webapp config connection-string set -g cloudvault-rg -n <webapp> -t SQLAzure \
      --settings Default='Server=tcp:<sqlserver>.database.windows.net,1433;Database=cloudvault;User ID=<sqladmin>;Password=<pw>;Encrypt=True;'

The app applies EF migrations on start (`MigrateAsync`), so create the migration first with
`dotnet ef migrations add InitialCreate` and commit the `Migrations` folder.

## 3. Deploy

Download the publish profile (portal: Web App > "Get publish profile"), add it as GitHub secret
`AZURE_WEBAPP_PUBLISH_PROFILE`, and add repository variable `AZURE_WEBAPP_NAME=<webapp>`.
Every push to `main` builds, tests and deploys (`.github/workflows/ci.yml`).

## 4. Backups (Level 4)

* Azure SQL: automated backups are on by default (point-in-time restore, 7 days). Extend:

      az sql db str-policy set -g cloudvault-rg -s <sqlserver> -n cloudvault --retention-days 14

* Blob storage: turn on soft delete, versioning and container soft delete.

      az storage account blob-service-properties update -g cloudvault-rg --account-name <storageacct> \
        --enable-delete-retention true --delete-retention-days 14 \
        --enable-container-delete-retention true --container-delete-retention-days 14 \
        --enable-versioning true

* In-app backup and restore (Phase 7): **Admin > Backup and restore** works with SQL Server, Express and LocalDB (not Azure SQL, which has no `BACKUP DATABASE` to a file).
  On a VM or server with its own SQL Server, make sure the SQL Server service account can write to `Backup:SqlPath` (or `Backup:Path`),
  copy the zip files off the machine regularly (Download, or copy the folder to Azure Blob / another disk), and turn on `Backup:AutoIntervalHours` for scheduled copies.

## 5. Monitoring (Level 5)

Create an Application Insights resource, then set its connection string as the
`APPLICATIONINSIGHTS_CONNECTION_STRING` app setting. The app starts sending telemetry when that setting exists.
Add an Application Insights availability test on `https://<webapp>.azurewebsites.net/health` from 3 regions
and an alert rule that emails you when it fails, plus alerts on server errors (5xx) and response time.

## 6. Recovery test (Level 5)

Do this once and write down how long it took.

1. Restore the SQL database to a new name:
   `az sql db restore -g cloudvault-rg -s <sqlserver> -n cloudvault --dest-name cloudvault-restoretest --time <UTC time>`
2. Point a staging slot or local copy at `cloudvault-restoretest` and log in.
3. Delete a test blob, then recover it from soft delete (portal: container > "Show deleted blobs" > Undelete).
4. Delete the test database afterwards.

## 7. Custom domain (Level 6)

Buy or use a domain, add a CNAME `www` -> `<webapp>.azurewebsites.net` and a TXT `asuid` record (value shown in the portal),
then:

    az webapp config hostname add -g cloudvault-rg --webapp-name <webapp> --hostname www.<yourdomain>
    az webapp config ssl create -g cloudvault-rg -n <webapp> --hostname www.<yourdomain>

Update `App__BaseUrl` to the new address so email links point to it.

## Notes

* Scale-out to more than one instance needs a shared queue (Azure Storage Queue / Service Bus) and shared temp storage instead of the
  in-memory channels and local `App_Data/tmp`.
* Local-disk fallback: with `Storage:Provider=Local` files live in `App_Data/uploads`; use Azure Blob in production.
* Replace `EicarTestScanner` with a real scanner (ClamAV or Defender for Storage) before real use.
