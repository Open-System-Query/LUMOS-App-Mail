using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace LUMOS.App.Mail;

public enum MailProtocolKind
{
    Imap = 0,
    Pop3 = 1
}

public sealed record MailProviderPreset(
    String Id,
    String Name,
    MailProtocolKind Protocol,
    String IncomingHost,
    Int32 IncomingPort,
    String SmtpHost,
    Int32 SmtpPort,
    String HelpNote);

public sealed record MailAccountConfig(
    String Id,
    String ProviderId,
    String Email,
    String Password,
    MailProtocolKind Protocol,
    String IncomingHost,
    Int32 IncomingPort,
    String SmtpHost,
    Int32 SmtpPort);

public sealed class MailMessageItem
{
    public String Id = String.Empty;
    public String Folder = "Inbox"; // Inbox, Sent, Drafts, Trash
    public String From = String.Empty;
    public String To = String.Empty;
    public String Subject = String.Empty;
    public String Preview = String.Empty;
    public String Body = String.Empty;
    public String DateLabel = String.Empty;
    public Boolean Unread;
    public Boolean Starred;
}

/// <summary>
/// Pure .NET 11 NativeAOT IMAP4rev1, POP3, SMTP, and RFC 2047/MIME protocol implementation
/// with built-in provider presets for Gmail, Outlook, iCloud Mail, Yahoo Mail, Fastmail,
/// and custom IMAP / POP3 servers.
/// </summary>
public static class MailProtocols
{
    public static readonly IReadOnlyList<MailProviderPreset> Presets =
    [
        new("gmail", "Gmail", MailProtocolKind.Imap, "imap.gmail.com", 993, "smtp.gmail.com", 465, "Use your Google App Password"),
        new("outlook", "Outlook / Microsoft 365", MailProtocolKind.Imap, "outlook.office365.com", 993, "smtp.office365.com", 587, "Supports Outlook.com and Microsoft 365"),
        new("icloud", "iCloud Mail", MailProtocolKind.Imap, "imap.mail.me.com", 993, "smtp.mail.me.com", 587, "Use an app-specific iCloud password"),
        new("yahoo", "Yahoo Mail", MailProtocolKind.Imap, "imap.mail.yahoo.com", 993, "smtp.mail.yahoo.com", 465, "Use a Yahoo app password"),
        new("fastmail", "Fastmail", MailProtocolKind.Imap, "imap.fastmail.com", 993, "smtp.fastmail.com", 465, "Use a Fastmail app password"),
        new("imap", "Custom IMAP", MailProtocolKind.Imap, "imap.example.com", 993, "smtp.example.com", 465, "Any standard IMAP + SMTP server"),
        new("pop3", "Custom POP3", MailProtocolKind.Pop3, "pop.example.com", 995, "smtp.example.com", 465, "Any standard POP3 + SMTP server")
    ];

    public static MailProviderPreset GetPreset(String id)
    {
        for (Int32 i = 0; i < Presets.Count; i++)
        {
            if (String.Equals(Presets[i].Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return Presets[i];
            }
        }

        return Presets[0];
    }

    public static (Boolean Ok, String Status, List<MailMessageItem> Messages) FetchRecent(MailAccountConfig acc, Int32 maxCount = 20)
    {
        if (String.IsNullOrWhiteSpace(acc.IncomingHost) || String.IsNullOrWhiteSpace(acc.Email))
        {
            return (false, "Enter email and server", []);
        }

        return acc.Protocol == MailProtocolKind.Pop3
            ? FetchPop3(acc, maxCount)
            : FetchImap(acc, maxCount);
    }

    private static (Boolean Ok, String Status, List<MailMessageItem> Messages) FetchImap(MailAccountConfig acc, Int32 maxCount)
    {
        List<MailMessageItem> list = [];
        try
        {
            using TcpClient tcp = ConnectWithTimeout(acc.IncomingHost, acc.IncomingPort, 8000);
            using Stream raw = tcp.GetStream();
            raw.ReadTimeout = 10000;
            raw.WriteTimeout = 8000;

            Stream stream = raw;
            if (acc.IncomingPort == 993)
            {
                SslStream ssl = new(raw, leaveInnerStreamOpen: false);
                ssl.AuthenticateAsClient(acc.IncomingHost);
                stream = ssl;
            }

            using StreamReader sr = new(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
            using StreamWriter sw = new(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

            _ = sr.ReadLine(); // Greeting
            if (acc.IncomingPort != 993)
            {
                sw.WriteLine("A000 STARTTLS");
                String st = ReadImapTagged(sr, "A000");
                if (st.Contains("A000 OK", StringComparison.OrdinalIgnoreCase))
                {
                    SslStream ssl = new(raw, leaveInnerStreamOpen: false);
                    ssl.AuthenticateAsClient(acc.IncomingHost);
                    stream = ssl;
                }
            }

            using StreamReader r = stream == raw ? sr : new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
            using StreamWriter w = stream == raw ? sw : new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

            w.WriteLine($"A001 LOGIN \"{EscapeImap(acc.Email)}\" \"{EscapeImap(acc.Password)}\"");
            String loginResp = ReadImapTagged(r, "A001");
            if (!loginResp.Contains("A001 OK", StringComparison.OrdinalIgnoreCase))
            {
                return (false, "Sign-in failed", list);
            }

            w.WriteLine("A002 SELECT INBOX");
            String selResp = ReadImapTagged(r, "A002");
            Int32 exists = ParseImapExists(selResp);
            if (exists <= 0)
            {
                w.WriteLine("A999 LOGOUT");
                return (true, "Inbox up to date", list);
            }

            Int32 startSeq = Math.Max(1, exists - maxCount + 1);
            for (Int32 seq = exists; seq >= startSeq; seq--)
            {
                String tag = $"F{seq}";
                w.WriteLine($"{tag} FETCH {seq} (FLAGS BODY.PEEK[HEADER.FIELDS (FROM TO SUBJECT DATE)] BODY.PEEK[TEXT]<0.1200>)");
                String chunk = ReadImapTagged(r, tag);
                MailMessageItem parsed = ParseRawMimeMessage($"imap-{seq}", chunk);
                parsed.Unread = !chunk.Contains("\\Seen", StringComparison.OrdinalIgnoreCase);
                parsed.Starred = chunk.Contains("\\Flagged", StringComparison.OrdinalIgnoreCase);
                list.Add(parsed);
            }

            w.WriteLine("A999 LOGOUT");
            return (true, $"Synced {list.Count} messages", list);
        }
        catch
        {
            return (false, "Unable to reach mail server", list);
        }
    }

    private static (Boolean Ok, String Status, List<MailMessageItem> Messages) FetchPop3(MailAccountConfig acc, Int32 maxCount)
    {
        List<MailMessageItem> list = [];
        try
        {
            using TcpClient tcp = ConnectWithTimeout(acc.IncomingHost, acc.IncomingPort, 8000);
            using Stream raw = tcp.GetStream();
            raw.ReadTimeout = 10000;
            raw.WriteTimeout = 8000;

            Stream stream = raw;
            if (acc.IncomingPort == 995)
            {
                SslStream ssl = new(raw, leaveInnerStreamOpen: false);
                ssl.AuthenticateAsClient(acc.IncomingHost);
                stream = ssl;
            }

            using StreamReader sr = new(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
            using StreamWriter sw = new(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

            String? greet = sr.ReadLine();
            if (greet is null || !greet.StartsWith("+OK", StringComparison.OrdinalIgnoreCase))
            {
                return (false, "Mail server unavailable", list);
            }

            if (acc.IncomingPort != 995)
            {
                sw.WriteLine("STLS");
                String? stls = sr.ReadLine();
                if (stls is not null && stls.StartsWith("+OK", StringComparison.OrdinalIgnoreCase))
                {
                    SslStream ssl = new(raw, leaveInnerStreamOpen: false);
                    ssl.AuthenticateAsClient(acc.IncomingHost);
                    stream = ssl;
                }
            }

            using StreamReader r = stream == raw ? sr : new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
            using StreamWriter w = stream == raw ? sw : new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

            w.WriteLine($"USER {acc.Email}");
            String? uResp = r.ReadLine();
            if (uResp is null || !uResp.StartsWith("+OK", StringComparison.OrdinalIgnoreCase))
                return (false, "Sign-in failed", list);

            w.WriteLine($"PASS {acc.Password}");
            String? pResp = r.ReadLine();
            if (pResp is null || !pResp.StartsWith("+OK", StringComparison.OrdinalIgnoreCase))
                return (false, "Sign-in failed", list);

            w.WriteLine("STAT");
            String? stat = r.ReadLine();
            Int32 count = 0;
            if (stat is not null && stat.StartsWith("+OK", StringComparison.OrdinalIgnoreCase))
            {
                String[] parts = stat.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2) _ = Int32.TryParse(parts[1], out count);
            }

            Int32 startIdx = Math.Max(1, count - maxCount + 1);
            for (Int32 idx = count; idx >= startIdx; idx--)
            {
                w.WriteLine($"TOP {idx} 35");
                String? line = r.ReadLine();
                if (line is null || !line.StartsWith("+OK", StringComparison.OrdinalIgnoreCase)) continue;
                StringBuilder rawMsg = new();
                while ((line = r.ReadLine()) is not null)
                {
                    if (line == ".") break;
                    rawMsg.AppendLine(line.StartsWith("..", StringComparison.Ordinal) ? line[1..] : line);
                }

                list.Add(ParseRawMimeMessage($"pop3-{idx}", rawMsg.ToString()));
            }

            w.WriteLine("QUIT");
            return (true, $"Synced {list.Count} messages", list);
        }
        catch
        {
            return (false, "Unable to reach mail server", list);
        }
    }

    public static (Boolean Ok, String Status) SendSmtp(MailAccountConfig acc, String to, String subject, String body)
    {
        if (String.IsNullOrWhiteSpace(acc.SmtpHost) || String.IsNullOrWhiteSpace(acc.Email) || String.IsNullOrWhiteSpace(to))
        {
            return (false, "Enter recipient and account details");
        }

        try
        {
            using TcpClient tcp = ConnectWithTimeout(acc.SmtpHost, acc.SmtpPort, 8000);
            using Stream raw = tcp.GetStream();
            raw.ReadTimeout = 10000;
            raw.WriteTimeout = 8000;

            Stream stream = raw;
            if (acc.SmtpPort == 465)
            {
                SslStream ssl = new(raw, leaveInnerStreamOpen: false);
                ssl.AuthenticateAsClient(acc.SmtpHost);
                stream = ssl;
            }

            using StreamReader sr = new(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
            using StreamWriter sw = new(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

            _ = ReadSmtpReply(sr);
            sw.WriteLine("EHLO lumos.local");
            String ehlo = ReadSmtpReply(sr);

            if (acc.SmtpPort != 465 && ehlo.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase))
            {
                sw.WriteLine("STARTTLS");
                String st = ReadSmtpReply(sr);
                if (st.StartsWith("220", StringComparison.Ordinal))
                {
                    SslStream ssl = new(raw, leaveInnerStreamOpen: false);
                    ssl.AuthenticateAsClient(acc.SmtpHost);
                    stream = ssl;
                }
            }

            using StreamReader r = stream == raw ? sr : new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
            using StreamWriter w = stream == raw ? sw : new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

            if (stream != raw)
            {
                w.WriteLine("EHLO lumos.local");
                _ = ReadSmtpReply(r);
            }

            w.WriteLine("AUTH LOGIN");
            if (!ReadSmtpReply(r).StartsWith("334", StringComparison.Ordinal)) return (false, "Sign-in refused");
            w.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(acc.Email)));
            if (!ReadSmtpReply(r).StartsWith("334", StringComparison.Ordinal)) return (false, "Sign-in refused");
            w.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(acc.Password)));
            if (!ReadSmtpReply(r).StartsWith("235", StringComparison.Ordinal)) return (false, "Sign-in failed");

            w.WriteLine($"MAIL FROM:<{acc.Email.Trim()}>");
            if (!ReadSmtpReply(r).StartsWith("250", StringComparison.Ordinal)) return (false, "Sender rejected");
            w.WriteLine($"RCPT TO:<{to.Trim()}>");
            if (!ReadSmtpReply(r).StartsWith("250", StringComparison.Ordinal)) return (false, "Recipient rejected");
            w.WriteLine("DATA");
            if (!ReadSmtpReply(r).StartsWith("354", StringComparison.Ordinal)) return (false, "Unable to send");

            w.WriteLine($"From: {acc.Email.Trim()}");
            w.WriteLine($"To: {to.Trim()}");
            w.WriteLine($"Subject: {subject.Trim()}");
            w.WriteLine($"Date: {DateTime.UtcNow:R}");
            w.WriteLine("MIME-Version: 1.0");
            w.WriteLine("Content-Type: text/plain; charset=utf-8");
            w.WriteLine();
            foreach (String line in body.Replace("\r\n", "\n").Split('\n'))
            {
                w.WriteLine(line.StartsWith('.') ? "." + line : line);
            }

            w.WriteLine(".");
            String sent = ReadSmtpReply(r);
            w.WriteLine("QUIT");
            return sent.StartsWith("250", StringComparison.Ordinal) ? (true, "Message sent") : (false, "Delivery failed");
        }
        catch
        {
            return (false, "Unable to send right now");
        }
    }

    public static MailMessageItem ParseRawMimeMessage(String id, String raw)
    {
        String from = DecodeRfc2047(ExtractHeader(raw, "From"));
        String to = DecodeRfc2047(ExtractHeader(raw, "To"));
        String subject = DecodeRfc2047(ExtractHeader(raw, "Subject"));
        String dateRaw = ExtractHeader(raw, "Date");

        Int32 split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (split < 0) split = raw.IndexOf("\n\n", StringComparison.Ordinal);
        String body = split >= 0 ? raw[(split + 2)..].Trim() : String.Empty;
        body = CleanMimeBody(body);

        if (String.IsNullOrWhiteSpace(from)) from = "Unknown sender";
        if (String.IsNullOrWhiteSpace(subject)) subject = "(No subject)";
        String preview = body.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (preview.Length > 96) preview = preview[..96] + "...";

        return new MailMessageItem
        {
            Id = id,
            Folder = "Inbox",
            From = from,
            To = to,
            Subject = subject,
            Preview = String.IsNullOrEmpty(preview) ? "(Empty message)" : preview,
            Body = String.IsNullOrEmpty(body) ? "(Empty message)" : body,
            DateLabel = ShortenDate(dateRaw),
            Unread = true
        };
    }

    public static String DecodeRfc2047(String input)
    {
        if (String.IsNullOrEmpty(input) || !input.Contains("=?", StringComparison.Ordinal)) return input.Trim();
        StringBuilder sb = new();
        Int32 pos = 0;
        while (pos < input.Length)
        {
            Int32 start = input.IndexOf("=?", pos, StringComparison.Ordinal);
            if (start < 0) { sb.Append(input[pos..]); break; }
            sb.Append(input[pos..start]);
            Int32 q1 = input.IndexOf('?', start + 2);
            Int32 q2 = q1 > 0 ? input.IndexOf('?', q1 + 1) : -1;
            Int32 end = q2 > 0 ? input.IndexOf("?=", q2 + 1, StringComparison.Ordinal) : -1;
            if (q1 < 0 || q2 < 0 || end < 0) { sb.Append(input[start..]); break; }

            String enc = input[(q1 + 1)..q2].ToUpperInvariant();
            String payload = input[(q2 + 1)..end];
            try
            {
                if (enc == "B")
                {
                    sb.Append(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
                }
                else if (enc == "Q")
                {
                    sb.Append(DecodeQuotedPrintable(payload.Replace('_', ' ')));
                }
                else
                {
                    sb.Append(payload);
                }
            }
            catch
            {
                sb.Append(payload);
            }

            pos = end + 2;
        }

        return sb.ToString().Trim();
    }

    public static String DecodeQuotedPrintable(String s)
    {
        List<Byte> bytes = new(s.Length);
        for (Int32 i = 0; i < s.Length; i++)
        {
            if (s[i] == '=' && i + 2 < s.Length && IsHex(s[i + 1]) && IsHex(s[i + 2]))
            {
                bytes.Add(Convert.ToByte(s.Substring(i + 1, 2), 16));
                i += 2;
            }
            else if (s[i] == '=' && i + 1 < s.Length && (s[i + 1] == '\r' || s[i + 1] == '\n'))
            {
                if (i + 2 < s.Length && s[i + 1] == '\r' && s[i + 2] == '\n') i += 2;
                else i++;
            }
            else
            {
                bytes.Add((Byte)(s[i] & 0x7F));
            }
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static String CleanMimeBody(String raw)
    {
        String text = raw;
        if (text.Contains("=20", StringComparison.Ordinal) || text.Contains("=\r\n", StringComparison.Ordinal) || text.Contains("=\n", StringComparison.Ordinal))
        {
            text = DecodeQuotedPrintable(text);
        }

        // Strip basic HTML tags if HTML-only message
        if (text.Contains("<html", StringComparison.OrdinalIgnoreCase) || text.Contains("<div", StringComparison.OrdinalIgnoreCase) || text.Contains("<p>", StringComparison.OrdinalIgnoreCase))
        {
            StringBuilder sb = new(text.Length);
            Boolean inTag = false;
            foreach (Char ch in text)
            {
                if (ch == '<') inTag = true;
                else if (ch == '>') { inTag = false; sb.Append(' '); }
                else if (!inTag) sb.Append(ch);
            }

            text = sb.ToString();
        }

        return text.Trim();
    }

    private static String ExtractHeader(String raw, String name)
    {
        String prefix = name + ":";
        foreach (String line in raw.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Length == 0) break;
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return line[prefix.Length..].Trim();
            }
        }

        return String.Empty;
    }

    private static String ShortenDate(String dateRaw)
    {
        if (String.IsNullOrWhiteSpace(dateRaw)) return "Today";
        Int32 comma = dateRaw.IndexOf(',');
        String s = comma >= 0 && comma + 1 < dateRaw.Length ? dateRaw[(comma + 1)..].Trim() : dateRaw.Trim();
        String[] parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[0]} {parts[1]}" : s[..Math.Min(10, s.Length)];
    }

    private static Boolean IsHex(Char c) => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f');
    private static String EscapeImap(String s) => (s ?? String.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static TcpClient ConnectWithTimeout(String host, Int32 port, Int32 timeoutMs)
    {
        TcpClient tcp = new();
        IAsyncResult ar = tcp.BeginConnect(host.Trim(), port, null, null);
        if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
        {
            tcp.Close();
            throw new TimeoutException();
        }

        tcp.EndConnect(ar);
        return tcp;
    }

    private static String ReadImapTagged(StreamReader r, String tag)
    {
        StringBuilder sb = new();
        String? line;
        while ((line = r.ReadLine()) is not null)
        {
            sb.AppendLine(line);
            if (line.StartsWith(tag + " ", StringComparison.OrdinalIgnoreCase)) break;
        }

        return sb.ToString();
    }

    private static Int32 ParseImapExists(String resp)
    {
        foreach (String line in resp.Split('\n'))
        {
            if (line.Contains("EXISTS", StringComparison.OrdinalIgnoreCase))
            {
                String[] parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && Int32.TryParse(parts[1], out Int32 n)) return n;
            }
        }

        return 0;
    }

    private static String ReadSmtpReply(StreamReader r)
    {
        StringBuilder sb = new();
        String? line;
        while ((line = r.ReadLine()) is not null)
        {
            sb.AppendLine(line);
            if (line.Length < 4 || line[3] == ' ') break;
        }

        return sb.ToString().Trim();
    }
}
