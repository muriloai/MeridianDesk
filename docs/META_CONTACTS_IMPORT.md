# Meta Contacts Import (Facebook & Instagram)

*English · [Português (Brasil)](pt-BR/META_CONTACTS_IMPORT.md) · [Docs Index](README.md)*

Meta does not provide a public desktop contact sync API, so Meridian Desk imports official **JSON/ZIP** exports from Meta Accounts Center **100% offline** on your machine.

## How the offline pipeline works

![Meta offline JSON/ZIP import pipeline](images/meta-offline-import.png)

```mermaid
flowchart LR
    Meta["1. Meta Accounts Center\nExport Connections as JSON (.zip)"] --> Parse["2. Local In-Memory Parser\nReads .zip directly\n(no need to unzip)"]
    Parse --> Match{"3. Deduplication\nOrigin · Phone · Email · Name"}
    Match -->|New| Create["Create Contact +\nSave Provenance"]
    Match -->|Already imported| Skip["Skip without duplicating"]
    Match -->|Possible duplicate| Review["Review Card in Contacts\nMerge or Keep Separate"]
```

## Step 1 — Request your export in Meta Accounts Center

1. Open [Meta Accounts Center — Your information and permissions](https://accountscenter.meta.com/info_and_permissions).
2. Select **Download your information** (or **Export your information**) → **Download or transfer information**.
3. Pick the profiles you want (**Facebook**, **Instagram**, or both) and continue.

## Step 2 — Select only contacts and connections

Choose **Specific types of information** so Meta generates a small file in minutes:

- **Facebook:** *Connections → Friends* (`friends_v2`) and optionally *Address book / Synced contacts* (`address_book.json`).
- **Instagram:** *Connections → Followers and following* and optionally *Synced contacts*.

Continue and choose **Download to device**.

## Step 3 — Pick JSON format (required)

| Setting | Value to select | Why |
| :--- | :--- | :--- |
| **Date range** | **All time** | Includes older connections. |
| **Format** | **JSON** | **Required.** Meta defaults to HTML, which cannot be imported. |
| **Media quality** | Low | Since no photos or videos are selected, the ZIP stays tiny. |

Click **Create files**.

## Step 4 — Download and import into Meridian Desk

1. Once Meta notifies you, download the `.zip` file. You do not need to extract it.
2. In Meridian Desk, open **Contacts → Import Meta** (or **Settings → Meta Contacts Import**), and select the `.zip` or `.json` file.

## Step 5 — Review duplicates

New contacts are created immediately with their origin (`MetaFacebook` or `MetaInstagram`). Possible duplicates or matching names appear in the **Import Review** card at the top of Contacts, where you can **Merge** (preserving your local notes) or **Keep separate** (remembering your choice for future imports).

## Quick tips

- **If it reports `"0 new imported"`:** check that you selected **JSON** instead of **HTML** in Step 3.
- **Privacy:** delete the downloaded `.zip` from `Downloads` after importing, since Meta's archive is unencrypted.
