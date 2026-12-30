# Google Cloud OAuth 2.0 Setup

*English · [Português (Brasil)](pt-BR/GOOGLE_CLOUD_OAUTH.md) · [Docs Index](README.md)*

Meridian Desk has no backend server. To sync Google Contacts, Calendar, Tasks, or your encrypted Private Vault on Drive, create a free **Desktop App** OAuth 2.0 credential in your own Google Cloud Console and import its `.json` file into Meridian Desk.

## How the connection works

```mermaid
flowchart LR
    GC["1. Google Cloud Console\nCreate Project · Enable APIs\nDownload client_secret.json"] --> App["2. Meridian Desk\nImport JSON in Settings\nPick services to sync"]
    App --> Browser["3. OAuth 2.0 PKCE Login\nBrowser -> 127.0.0.1/callback"]
    Browser --> Vault[("4. Encrypted inside .mdvault\nAES-256-GCM")]
    Vault --> Sync["5. Manual Sync\nPull -> 3-Way Audit -> Push"]
```

## Step 1 — Create a Google Cloud project

1. Open [Google Cloud Console](https://console.cloud.google.com/).
2. Click the project selector at the top left, choose **New Project** (for example `Meridian Desk Personal`), and click **Create**.

## Step 2 — Enable only the APIs you plan to use

Go to **APIs & Services → Library** and enable only the modules you want to sync:

| Meridian Desk Module | Google Cloud API |
| :--- | :--- |
| **Contacts** | **Google People API** |
| **Schedule** | **Google Calendar API** |
| **Tasks** | **Google Tasks API** |
| **Private Vault (optional)** | **Google Drive API** |

## Step 3 — Configure the OAuth consent screen (Testing mode)

1. Open **Google Auth Platform → Overview / Audience** (or **APIs & Services → OAuth consent screen**).
2. Click **Get started**, name the app `Meridian Desk`, enter your email, and choose **External**.
3. Under **Audience**:
   - Keep publishing status in **Testing** (personal use does not require Google commercial verification).
   - Under **Test users**, click **+ Add users** and add every `@gmail.com` address you plan to connect (up to 100 accounts free), then click **Save**.

## Step 4 — Create a Desktop App credential

1. Go to **APIs & Services → Credentials** (or **Google Auth Platform → Clients**).
2. Click **+ Create credentials → OAuth client ID**.
3. Choose **Desktop app** (do **not** choose Web application; Desktop app is required for loopback `127.0.0.1` PKCE callbacks).
4. Click **Create**, then **Download JSON**.

## Step 5 — Import and connect in Meridian Desk

1. Unlock your vault and open **Settings → Google Accounts**.
2. Expand **Application OAuth configuration** and click **Import JSON...** to select your downloaded file.
3. Check the services you want to authorize and click **Connect Google**.
4. In your browser, click **Continue** on the *Testing mode* notice and grant permissions.
5. Once verified, the credential is encrypted with AES-256-GCM inside your `.mdvault`. You can safely delete the downloaded `.json` file from `Downloads`.

## Step 6 — Manual sync and conflict handling

Nothing syncs silently in the background. Open **Sync & Audit** to review field-by-field diffs (*Google Original* vs. *Local Edit*) before uploading. When you click **Sync Google**, the app pulls first; if an item changed both locally and on Google, push is blocked and both versions appear side by side for 1-click resolution (**Keep local**, **Use cloud**, or **Merge**).

![3-way conflict audit and protection](images/google-3way-audit.png)

## Troubleshooting

| Symptom | Cause and fix |
| :--- | :--- |
| **`403: access_denied`** during login | Your email is missing from **Test users** (Step 3). |
| **`403 Forbidden`** during sync | The API for that module is not enabled in **Library** (Step 2), or disable that service toggle on the account. |
| **Newer remote schema warning** | Another device synced with a newer Meridian Desk version. Local offline usage stays available until you update the app. |
