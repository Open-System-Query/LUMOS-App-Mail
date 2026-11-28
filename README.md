# LUMOS-App-Mail

Native multi-account email client for [LUMOS](https://github.com/Open-System-Query/LUMOS) supporting IMAP, POP3, and SMTP.

[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-blue.svg)](LICENSE)

<p>
  <img src="docs/media/preview.png" alt="LUMOS Mail" width="280" />
</p>

---

## Features

- **One-Tap Provider Presets:** Preconfigured incoming and outgoing TLS settings for **Gmail**, **Outlook / Microsoft 365**, **iCloud Mail**, **Yahoo Mail**, **Fastmail**, **Custom IMAP**, and **Custom POP3**.
- **Native Mail Protocols:** Supports IMAP, POP3, and SMTP over TLS/STARTTLS with MIME message decoding.
- **Mailbox & Reader:** Compact LUMUI comboboxes for folders (`Inbox`, `Starred`, `Sent`, `Drafts`, `Trash`), provider presets, and protocol choice, plus message reading, starring, deleting, and Compose / Reply / Forward.
- **Presentation-Aware UI:** Adapts cleanly to both **Mosaic** and **Aura** presentations across smartphone and desktop.

## Manifest

| Field | Value |
| --- | --- |
| **App ID** | `mail` |
| **Category** | Communication |
| **Permissions** | `hardware.network`, `storage.files` |
| **SDK Services** | `Network`, `Storage`, `System` |

## Storage

- `/data/lumos/mail_accounts.cfg`: saved account configurations
- `/data/lumos/mail_messages.cfg`: local cached mailbox messages

## Building

Built independently against `LUMOS.Sdk` and packaged as a `.lumos` app:

```sh
# Standalone check
dotnet build Source/LUMOS.App.Mail/LUMOS.App.Mail.csproj -c Release

# Package and install over USB
ldb pack . ./mail.lumos
ldb install ./mail.lumos
```

## License

GPL-3.0-only. See [LICENSE](LICENSE).
