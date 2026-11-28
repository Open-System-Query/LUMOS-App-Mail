using System.Text;
using LUMOS.Sdk;
using LUMOS.UI;
using LUMOS.Core;

namespace LUMOS.App.Mail;

/// <summary>
/// First-class LUMOS Mail application built on LUMUI supporting POP3, IMAP, SMTP,
/// and built-in presets for Gmail, Outlook, iCloud Mail, Yahoo Mail, and Fastmail.
/// </summary>
public sealed class LumosMailApp : ILumosApp
{
    private const String StoreDir = "/data/lumos/mail";
    private const String AccountsFile = "/data/lumos/mail/accounts.tsv";
    private const String MessagesFile = "/data/lumos/mail/messages.tsv";
    private static readonly String[] Folders = ["Inbox", "Starred", "Sent", "Drafts", "Trash"];

    private readonly ILumosAppContext _ctx;
    private readonly LumuiFramebufferFrontend _lumui = new();
    private readonly List<MailAccountConfig> _accounts = [];
    private readonly List<MailMessageItem> _messages = [];

    private Int32 _tab; // 0=Mailbox, 1=Accounts
    private Int32 _folderIdx;
    private Int32 _activeAccountIdx;
    private MailMessageItem? _openMessage;
    private Boolean _composeOpen;
    private Int32 _scrollPx;

    // Compose state
    private String _draftTo = String.Empty;
    private String _draftSubject = String.Empty;
    private String _draftBody = String.Empty;

    // Account editor state
    private Int32 _presetIdx; // Index into MailProtocols.Presets
    private Int32 _protoIdx;  // 0=IMAP, 1=POP3
    private String _editEmail = String.Empty;
    private String _editPassword = String.Empty;
    private String _editInHost = "imap.gmail.com";
    private String _editInPort = "993";
    private String _editSmtpHost = "smtp.gmail.com";
    private String _editSmtpPort = "465";

    private Int32 _focusedField = -1; // 0=To, 1=Subject, 2=Body, 10=Email, 11=Pass, 12=InHost, 13=InPort, 14=SmtpHost, 15=SmtpPort
    private Boolean _keyboardOpen;
    private volatile Boolean _syncing;
    private String _statusBanner = String.Empty;

    public LumosMailApp(ILumosAppContext ctx)
    {
        _ctx = ctx;
        LoadAccounts();
        LoadMessages();
        if (_accounts.Count > 0) ApplyAccountToEditor(_accounts[0]);
    }

    public String AppId => AppModule.Manifest.Id;
    public LumosAppManifest Manifest => AppModule.Manifest;
    public Boolean IsKeyboardOpen => _keyboardOpen;
    public Boolean NeedsPeriodicTick => _syncing;

    public Boolean OnHardwareBack()
    {
        if (_lumui.CloseComboIfOpen())
        {
            return true;
        }

        if (_keyboardOpen)
        {
            _keyboardOpen = false;
            return true;
        }

        if (_composeOpen)
        {
            _composeOpen = false;
            _focusedField = -1;
            return true;
        }

        if (_openMessage is not null)
        {
            _openMessage = null;
            _scrollPx = 0;
            return true;
        }

        return false;
    }

    public void OnVerticalScroll(Int32 dy) => _scrollPx = Math.Max(0, _scrollPx - dy);

    public void OnKeyInput(Char ch, Boolean isBackspace, Boolean isEnter)
    {
        if (isEnter && _focusedField != 2)
        {
            _keyboardOpen = false;
            _focusedField = -1;
            return;
        }

        ref String target = ref GetFocusedFieldRef();
        if (isEnter && _focusedField == 2)
        {
            target += '\n';
            return;
        }

        if (isBackspace)
        {
            if (target.Length > 0) target = target[..^1];
        }
        else if (ch >= 0x20 && target.Length < 4000)
        {
            target += ch;
        }
    }

    public Boolean OnClipboardShortcut(Boolean isCopy, Boolean isCut, Boolean isPaste)
    {
        if (_focusedField < 0) return false;
        ref String target = ref GetFocusedFieldRef();
        if (isCopy && !String.IsNullOrEmpty(target))
        {
            LumosClipboardStore.SetText(target);
            return true;
        }

        if (isCut && !String.IsNullOrEmpty(target))
        {
            LumosClipboardStore.SetText(target);
            target = String.Empty;
            return true;
        }

        if (isPaste && LumosClipboardStore.Current is { Kind: LumosClipboardKind.Text, Text: { Length: > 0 } pasted })
        {
            if (target.Length + pasted.Length <= 4000) target += pasted;
            return true;
        }

        return false;
    }

    public Boolean HandleAction(HitBox hit, Int32 tapX, Int32 tapY)
    {
        if (_lumui.TryHandleComboHit(hit))
        {
            return true;
        }

        if (hit.Action == LiteAction.MailSelectFolder && !String.IsNullOrEmpty(hit.StrParam))
        {
            if (hit.StrParam.StartsWith("mail_folder:", StringComparison.Ordinal))
            {
                _folderIdx = Math.Clamp(hit.Param, 0, Folders.Length - 1);
                _lumui.CloseComboIfOpen();
                _scrollPx = 0;
                return true;
            }

            if (hit.StrParam.StartsWith("mail_provider:", StringComparison.Ordinal) && hit.Param >= 0 && hit.Param < MailProtocols.Presets.Count)
            {
                _presetIdx = hit.Param;
                MailProviderPreset pr = MailProtocols.Presets[hit.Param];
                _protoIdx = (Int32)pr.Protocol;
                _editInHost = pr.IncomingHost;
                _editInPort = pr.IncomingPort.ToString();
                _editSmtpHost = pr.SmtpHost;
                _editSmtpPort = pr.SmtpPort.ToString();
                _lumui.CloseComboIfOpen();
                return true;
            }

            if (hit.StrParam.StartsWith("mail_proto:", StringComparison.Ordinal))
            {
                _protoIdx = Math.Clamp(hit.Param, 0, 1);
                _editInPort = _protoIdx == 1 ? "995" : "993";
                _lumui.CloseComboIfOpen();
                return true;
            }
        }

        switch (hit.Action)
        {
            case LiteAction.MailTab:
                _tab = Math.Clamp(hit.Param, 0, 1);
                _openMessage = null;
                _composeOpen = false;
                _keyboardOpen = false;
                _scrollPx = 0;
                return true;

            case LiteAction.MailSelectMessage:
            {
                List<MailMessageItem> vis = GetVisibleMessages();
                if (hit.Param >= 0 && hit.Param < vis.Count)
                {
                    _openMessage = vis[hit.Param];
                    _openMessage.Unread = false;
                    _scrollPx = 0;
                    SaveMessages();
                }

                return true;
            }

            case LiteAction.MailBack:
                if (_composeOpen) { _composeOpen = false; _keyboardOpen = false; }
                else { _openMessage = null; _scrollPx = 0; }
                return true;

            case LiteAction.MailCompose:
                _composeOpen = true;
                _openMessage = null;
                _draftTo = String.Empty;
                _draftSubject = String.Empty;
                _draftBody = String.Empty;
                _focusedField = 0;
                _keyboardOpen = true;
                return true;

            case LiteAction.MailReply:
                if (_openMessage is not null)
                {
                    _draftTo = _openMessage.From;
                    _draftSubject = _openMessage.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
                        ? _openMessage.Subject
                        : $"Re: {_openMessage.Subject}";
                    _draftBody = String.Empty;
                    _composeOpen = true;
                    _openMessage = null;
                    _focusedField = 2;
                    _keyboardOpen = true;
                }

                return true;

            case LiteAction.MailForward:
                if (_openMessage is not null)
                {
                    _draftTo = String.Empty;
                    _draftSubject = $"Fwd: {_openMessage.Subject}";
                    _draftBody = $"\n--- {_openMessage.From} ---\n{_openMessage.Body}";
                    _composeOpen = true;
                    _openMessage = null;
                    _focusedField = 0;
                    _keyboardOpen = true;
                }

                return true;

            case LiteAction.MailToggleStar:
            {
                MailMessageItem? target = _openMessage;
                if (target is null)
                {
                    List<MailMessageItem> vis = GetVisibleMessages();
                    if (hit.Param >= 0 && hit.Param < vis.Count) target = vis[hit.Param];
                }

                if (target is not null)
                {
                    target.Starred = !target.Starred;
                    SaveMessages();
                }

                return true;
            }

            case LiteAction.MailDeleteMessage:
                if (_openMessage is not null)
                {
                    if (_openMessage.Folder == "Trash") _messages.Remove(_openMessage);
                    else _openMessage.Folder = "Trash";
                    _openMessage = null;
                    SaveMessages();
                }

                return true;

            case LiteAction.MailFocusField:
                _focusedField = hit.Param;
                _keyboardOpen = true;
                return true;

            case LiteAction.MailSaveDraft:
                _messages.Insert(0, new MailMessageItem
                {
                    Id = $"draft-{DateTime.UtcNow.Ticks:x}",
                    Folder = "Drafts",
                    From = _accounts.Count > 0 ? _accounts[_activeAccountIdx].Email : "you@lumos.local",
                    To = _draftTo.Trim(),
                    Subject = String.IsNullOrWhiteSpace(_draftSubject) ? "(Draft)" : _draftSubject.Trim(),
                    Preview = _draftBody.Replace('\n', ' ').Trim(),
                    Body = _draftBody,
                    DateLabel = LumosClockSettings.FormatTime(LumosClockSettings.GetLocalNow())
                });
                _composeOpen = false;
                _keyboardOpen = false;
                _statusBanner = "Draft saved";
                SaveMessages();
                return true;

            case LiteAction.MailSendMessage:
                SendComposeMessage();
                return true;

            case LiteAction.MailSaveAccount:
                SaveEditorAccount();
                return true;

            case LiteAction.MailSyncNow:
                StartSyncActiveAccount();
                return true;

            case LiteAction.MailSelectAccount:
                if (hit.Param >= 0 && hit.Param < _accounts.Count)
                {
                    _activeAccountIdx = hit.Param;
                    ApplyAccountToEditor(_accounts[hit.Param]);
                }

                return true;
        }

        return false;
    }

    public void Render(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH)
    {
        fb.FillRect(0, 0, fb.Width, fb.Height, th.Bg);
        Int32 pad = LumuiChrome.PagePad(fb);
        Int32 fw = fb.Width - (pad * 2);
        Int32 kbH = _keyboardOpen && !fb.SuppressSoftKeyboard ? LiteUiPrimitives.KeyboardHeight(fb, showSuggestions: false) : 0;

        if (_composeOpen)
        {
            RenderCompose(fb, hits, th, barH, navH, kbH, pad, fw);
            return;
        }

        if (_openMessage is not null)
        {
            RenderReader(fb, hits, th, barH, navH, pad, fw, _openMessage);
            return;
        }

        Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "COMMUNICATION", "Mail",
            extraAction: _tab == 0 ? LiteAction.MailCompose : LiteAction.None,
            extraGlyph: LumuiDesignTokens.Glyphs.Pen);
        y = LumuiChrome.DrawPivotHeader(fb, hits, th, y, ["Mailbox", "Accounts"], _tab, LiteAction.MailTab);

        if (!String.IsNullOrEmpty(_statusBanner))
        {
            Int32 bH = fb.Sc(32);
            fb.FillRoundedRect(pad, y, fw, bH, fb.Sc(8), th.Surface2);
            fb.DrawText(pad + fb.Sc(12), y + fb.Sc(21), LumuiLocale.T(_statusBanner), fb.Sc(12), 1, th.InkAccent, fw - fb.Sc(24));
            y += bH + fb.Sc(8);
        }

        if (_tab == 0)
        {
            RenderMailbox(fb, hits, th, y, navH, pad, fw);
        }
        else
        {
            RenderAccounts(fb, hits, th, y, navH, kbH, pad, fw);
        }
    }

    private void RenderMailbox(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 startY, Int32 navH, Int32 pad, Int32 fw)
    {
        Int32 appBarH = LumuiChrome.AppBarHeight(fb);
        Int32 viewBot = fb.Height - navH - appBarH - fb.Sc(6);

        // Compact Folder Combobox (LUMUI Kind = "choice")
        List<LumuiOptionItem> fOpts = [];
        for (Int32 i = 0; i < Folders.Length; i++) fOpts.Add(new LumuiOptionItem { Id = $"mail_folder:{i}", Label = Folders[i] });
        LumuiSurfaceDocument fDoc = new()
        {
            AppId = "mail",
            SurfaceId = "mail.folder",
            Title = "Mail",
            Pages =
            [
                new LumuiPage
                {
                    Id = "folder",
                    Title = "Mail",
                    Regions =
                    [
                        new LumuiRegion
                        {
                            Id = "folder_reg",
                            Kind = "section",
                            Label = "",
                            Items =
                            [
                                new LumuiComponent
                                {
                                    Id = "mail_folder",
                                    Label = "Folder",
                                    Kind = "choice",
                                    StringValue = $"mail_folder:{_folderIdx}",
                                    ActionId = "mail_folder",
                                    Options = fOpts
                                }
                            ]
                        }
                    ]
                }
            ]
        };
        _lumui.BindFrame(fb, hits, startY, viewBot, 0, id =>
            id == "mail_folder" ? (LiteAction.MailSelectFolder, 0, null) : (LiteAction.None, 0, null),
            themeOverride: th);
        _lumui.RenderSurface(fDoc);
        Int32 y = startY + _lumui.LastContentHeight;

        List<MailMessageItem> visible = GetVisibleMessages();
        Boolean aura = LumosPresentationRegistry.Current.IsAuraChrome;

        if (visible.Count == 0)
        {
            Boolean noAcct = _accounts.Count == 0;
            LumuiChrome.DrawEmptyState(fb, hits, th, y, viewBot, LumuiDesignTokens.Glyphs.Inbox, noAcct ? "No messages yet" : "No messages in this folder");
        }
        else
        {
            Int32 rowH = fb.Sc(82);
            fb.SetClip(0, y, fb.Width, Math.Max(y + 1, viewBot));
            for (Int32 i = 0; i < visible.Count; i++)
            {
                Int32 ry = y + (i * (rowH + fb.Sc(6))) - _scrollPx;
                if (ry + rowH < y || ry > viewBot) continue;

                MailMessageItem m = visible[i];
                if (aura)
                {
                    fb.FillGlossyRoundedRect(pad, ry, fw, rowH, fb.Sc(11), LiteUiPrimitives.LightenColor(th.Surface, 0.04f), LiteUiPrimitives.DarkenColor(th.Surface, 0.94f), glossySheen: false);
                    fb.StrokeRoundedRect(pad, ry, fw, rowH, fb.Sc(11), 1, m.Unread ? th.Accent : th.Hairline);
                }
                else
                {
                    fb.FillRect(pad, ry, fw, rowH, th.Surface);
                    fb.FillRect(pad, ry, fb.Sc(3), rowH, m.Unread ? th.Accent : th.Hairline);
                }

                Int32 tx = pad + fb.Sc(14);
                Int32 dateW = fb.MeasureText(m.DateLabel, fb.Sc(11), 0);
                fb.DrawText(tx, ry + fb.Sc(24), m.From, fb.Sc(14), m.Unread ? 1 : 0, th.Ink, fw - dateW - fb.Sc(40));
                fb.DrawText(pad + fw - dateW - fb.Sc(12), ry + fb.Sc(23), m.DateLabel, fb.Sc(11), 0, m.Unread ? th.InkAccent : th.Ink2, dateW + 6);
                fb.DrawText(tx, ry + fb.Sc(45), m.Subject, fb.Sc(13.5f), m.Unread ? 1 : 0, th.Ink, fw - fb.Sc(48));
                fb.DrawText(tx, ry + fb.Sc(66), m.Preview, fb.Sc(11.5f), 0, th.Ink2, fw - fb.Sc(48));

                fb.DrawGlyphCentered(pad + fw - fb.Sc(20), ry + fb.Sc(54), LumuiDesignTokens.Glyphs.Star, fb.Sc(13), m.Starred ? 4 : 3, m.Starred ? FramebufferCanvas.Hex(0xF59E0B) : th.Hairline);
                LiteUiPrimitives.AddHit(fb, hits, pad + fw - fb.Sc(38), ry + fb.Sc(34), fb.Sc(36), fb.Sc(40), LiteAction.MailToggleStar, i);
                LiteUiPrimitives.AddHit(fb, hits, pad, ry, fw - fb.Sc(40), rowH, LiteAction.MailSelectMessage, i);
            }

            fb.ResetClip();
        }

        LumuiChrome.DrawBottomAppBar(fb, hits, th, navH,
        [
            new LumuiAppBarItem(LumuiDesignTokens.Glyphs.Pen, "Compose", LiteAction.MailCompose),
            new LumuiAppBarItem(LumuiDesignTokens.Glyphs.Refresh, _syncing ? "Syncing" : "Sync", LiteAction.MailSyncNow),
            new LumuiAppBarItem(LumuiDesignTokens.Glyphs.User, "Accounts", LiteAction.MailTab, 1)
        ]);
    }

    private void RenderReader(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH, Int32 pad, Int32 fw, MailMessageItem m)
    {
        Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, barH, m.Folder.ToUpperInvariant(), m.Subject,
            navAction: LiteAction.MailBack,
            extraAction: LiteAction.MailToggleStar,
            extraGlyph: LumuiDesignTokens.Glyphs.Star);

        Int32 appBarH = LumuiChrome.AppBarHeight(fb);
        Int32 viewBot = fb.Height - navH - appBarH - fb.Sc(8);

        // Sender header card
        Int32 hdrH = fb.Sc(64);
        fb.FillRoundedRect(pad, y, fw, hdrH, fb.Sc(10), th.Surface);
        fb.StrokeRoundedRect(pad, y, fw, hdrH, fb.Sc(10), 1, th.Hairline);
        fb.DrawText(pad + fb.Sc(14), y + fb.Sc(26), m.From, fb.Sc(14.5f), 1, th.Ink, fw - fb.Sc(28));
        String meta = $"{LumuiLocale.T("To")}: {(String.IsNullOrEmpty(m.To) ? "You" : m.To)} · {m.DateLabel}";
        fb.DrawText(pad + fb.Sc(14), y + fb.Sc(48), meta, fb.Sc(11.5f), 0, th.Ink2, fw - fb.Sc(28));
        y += hdrH + fb.Sc(14);

        fb.SetClip(0, y, fb.Width, Math.Max(y + 1, viewBot));
        fb.DrawWrappedText(pad, y + fb.Sc(18) - _scrollPx, m.Body, fb.Sc(14), 0, th.Ink, fw, fb.Sc(22), 80);
        fb.ResetClip();

        LumuiChrome.DrawBottomAppBar(fb, hits, th, navH,
        [
            new LumuiAppBarItem(LumuiDesignTokens.Glyphs.Reply, "Reply", LiteAction.MailReply),
            new LumuiAppBarItem(LumuiDesignTokens.Glyphs.PaperPlane, "Forward", LiteAction.MailForward),
            new LumuiAppBarItem(LumuiDesignTokens.Glyphs.Trash, "Delete", LiteAction.MailDeleteMessage)
        ]);
    }

    private void RenderCompose(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH, Int32 kbH, Int32 pad, Int32 fw)
    {
        Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "MAIL", "New message", navAction: LiteAction.MailBack);
        y = DrawField(fb, hits, th, pad, y, fw, "To", _draftTo, "name@example.com", 0, fb.Sc(42));
        y = DrawField(fb, hits, th, pad, y, fw, "Subject", _draftSubject, "Message subject", 1, fb.Sc(42));
        Int32 bodyH = Math.Max(fb.Sc(110), fb.Height - navH - kbH - y - fb.Sc(74));
        y = DrawField(fb, hits, th, pad, y, fw, "Message", _draftBody, "Write your message...", 2, bodyH, multiLine: true);

        Int32 halfW = (fw - fb.Sc(8)) / 2;
        LiteUiPrimitives.DrawButton(fb, hits, pad, y, halfW, fb.Sc(44), th.Accent, 0, FramebufferCanvas.Hex(0xFFFFFF), "Send", fb.Sc(14), 1, LiteAction.MailSendMessage);
        LiteUiPrimitives.DrawButton(fb, hits, pad + halfW + fb.Sc(8), y, fw - halfW - fb.Sc(8), fb.Sc(44), th.Surface, th.Hairline, th.Ink, "Save draft", fb.Sc(14), 1, LiteAction.MailSaveDraft);
    }

    private void RenderAccounts(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 startY, Int32 navH, Int32 kbH, Int32 pad, Int32 fw)
    {
        Int32 viewBot = fb.Height - navH - kbH - fb.Sc(8);
        Int32 y = startY - _scrollPx;

        List<LumuiOptionItem> provOpts = [];
        for (Int32 i = 0; i < MailProtocols.Presets.Count; i++)
        {
            provOpts.Add(new LumuiOptionItem { Id = $"mail_provider:{i}", Label = MailProtocols.Presets[i].Name });
        }

        List<LumuiOptionItem> protoOpts =
        [
            new() { Id = "mail_proto:0", Label = "IMAP (recommended)" },
            new() { Id = "mail_proto:1", Label = "POP3" }
        ];

        LumuiSurfaceDocument accDoc = new()
        {
            AppId = "mail",
            SurfaceId = "mail.account",
            Title = "Accounts",
            Pages =
            [
                new LumuiPage
                {
                    Id = "accounts",
                    Title = "Accounts",
                    Regions =
                    [
                        new LumuiRegion
                        {
                            Id = "acc_reg",
                            Kind = "section",
                            Label = "",
                            Items =
                            [
                                new LumuiComponent { Id = "mail_provider", Label = "Mail provider", Kind = "choice", StringValue = $"mail_provider:{_presetIdx}", ActionId = "mail_provider", Options = provOpts },
                                new LumuiComponent { Id = "mail_proto", Label = "Incoming protocol", Kind = "choice", StringValue = $"mail_proto:{_protoIdx}", ActionId = "mail_proto", Options = protoOpts }
                            ]
                        }
                    ]
                }
            ]
        };
        _lumui.BindFrame(fb, hits, y, viewBot, 0, id =>
        {
            if (id is "mail_provider" or "mail_proto")
                return (LiteAction.MailSelectFolder, 0, null);
            return (LiteAction.None, 0, null);
        }, themeOverride: th);
        _lumui.RenderSurface(accDoc);
        y += _lumui.LastContentHeight;

        String help = MailProtocols.Presets[Math.Clamp(_presetIdx, 0, MailProtocols.Presets.Count - 1)].HelpNote;
        fb.DrawText(pad, y + fb.Sc(10), LumuiLocale.T(help), fb.Sc(11.5f), 0, th.Ink2, fw);
        y += fb.Sc(22);

        y = DrawField(fb, hits, th, pad, y, fw, "Email address", _editEmail, "you@gmail.com", 10, fb.Sc(42));
        y = DrawField(fb, hits, th, pad, y, fw, "Password", new String('•', _editPassword.Length), "Password or app password", 11, fb.Sc(42));
        y = DrawField(fb, hits, th, pad, y, fw, "Incoming server", _editInHost, "imap.gmail.com", 12, fb.Sc(42));
        y = DrawField(fb, hits, th, pad, y, fw, "Incoming port", _editInPort, "993", 13, fb.Sc(42));
        y = DrawField(fb, hits, th, pad, y, fw, "Outgoing server (SMTP)", _editSmtpHost, "smtp.gmail.com", 14, fb.Sc(42));
        y = DrawField(fb, hits, th, pad, y, fw, "Outgoing port", _editSmtpPort, "465", 15, fb.Sc(42));

        Int32 halfW = (fw - fb.Sc(8)) / 2;
        LiteUiPrimitives.DrawButton(fb, hits, pad, y, halfW, fb.Sc(44), th.Accent, 0, FramebufferCanvas.Hex(0xFFFFFF), "Save & sync", fb.Sc(13.5f), 1, LiteAction.MailSaveAccount);
        LiteUiPrimitives.DrawButton(fb, hits, pad + halfW + fb.Sc(8), y, fw - halfW - fb.Sc(8), fb.Sc(44), th.Surface, th.Hairline, th.Ink, "Sync now", fb.Sc(13.5f), 1, LiteAction.MailSyncNow);
    }

    private Int32 DrawField(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 pad, Int32 y, Int32 fw, String label, String value, String placeholder, Int32 fieldId, Int32 h, Boolean multiLine = false)
    {
        fb.DrawText(pad, y + fb.Sc(11), LumuiLocale.T(label).ToUpperInvariant(), fb.Sc(10), 1, th.InkAccent, fw);
        y += fb.Sc(17);
        Boolean focused = _focusedField == fieldId;
        if (LumosPresentationRegistry.Current.IsAuraChrome)
        {
            fb.FillRoundedRect(pad, y, fw, h, fb.Sc(9), th.Surface);
            fb.StrokeRoundedRect(pad, y, fw, h, fb.Sc(9), 1, focused ? th.Accent : th.Hairline);
        }
        else
        {
            fb.FillRect(pad, y, fw, h, th.Surface);
            fb.StrokeRect(pad, y, fw, h, 1, focused ? th.Accent : th.Hairline);
        }

        String disp = String.IsNullOrEmpty(value) ? LumuiLocale.T(placeholder) : (focused ? value + "|" : value);
        if (multiLine)
        {
            fb.DrawWrappedText(pad + fb.Sc(12), y + fb.Sc(22), disp, fb.Sc(13.5f), 0, String.IsNullOrEmpty(value) ? th.Ink2 : th.Ink, fw - fb.Sc(24), fb.Sc(20), 6);
        }
        else
        {
            fb.DrawText(pad + fb.Sc(12), y + fb.Sc(26), disp, fb.Sc(13.5f), 0, String.IsNullOrEmpty(value) ? th.Ink2 : th.Ink, fw - fb.Sc(24));
        }

        LiteUiPrimitives.AddHit(fb, hits, pad, y, fw, h, LiteAction.MailFocusField, fieldId);
        return y + h + fb.Sc(10);
    }

    private List<MailMessageItem> GetVisibleMessages()
    {
        String f = Folders[_folderIdx];
        if (f == "Starred") return _messages.Where(m => m.Starred && m.Folder != "Trash").ToList();
        return _messages.Where(m => String.Equals(m.Folder, f, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void SendComposeMessage()
    {
        String to = _draftTo.Trim();
        String subj = String.IsNullOrWhiteSpace(_draftSubject) ? "(No subject)" : _draftSubject.Trim();
        String body = _draftBody;
        _composeOpen = false;
        _keyboardOpen = false;
        _focusedField = -1;

        MailMessageItem sentItem = new()
        {
            Id = $"sent-{DateTime.UtcNow.Ticks:x}",
            Folder = "Sent",
            From = _accounts.Count > 0 ? _accounts[_activeAccountIdx].Email : "you@lumos.local",
            To = to,
            Subject = subj,
            Preview = body.Replace('\n', ' ').Trim(),
            Body = body,
            DateLabel = LumosClockSettings.FormatTime(LumosClockSettings.GetLocalNow())
        };
        _messages.Insert(0, sentItem);
        SaveMessages();

        if (_accounts.Count > 0 && !String.IsNullOrWhiteSpace(_accounts[_activeAccountIdx].Password))
        {
            MailAccountConfig acc = _accounts[_activeAccountIdx];
            _statusBanner = "Sending...";
            _syncing = true;
            Thread t = new(() =>
            {
                (_, String status) = MailProtocols.SendSmtp(acc, to, subj, body);
                _statusBanner = status;
                _syncing = false;
            }) { IsBackground = true, Name = "LumosMailSend" };
            t.Start();
        }
        else
        {
            _statusBanner = "Saved to Sent";
        }
    }

    private void SaveEditorAccount()
    {
        Int32 inPort = Int32.TryParse(_editInPort, out Int32 ip) ? Math.Clamp(ip, 1, 65535) : 993;
        Int32 smtpPort = Int32.TryParse(_editSmtpPort, out Int32 sp) ? Math.Clamp(sp, 1, 65535) : 465;
        String provId = MailProtocols.Presets[Math.Clamp(_presetIdx, 0, MailProtocols.Presets.Count - 1)].Id;
        MailAccountConfig cfg = new(
            Id: $"acc-{_activeAccountIdx}",
            ProviderId: provId,
            Email: _editEmail.Trim(),
            Password: _editPassword,
            Protocol: (MailProtocolKind)_protoIdx,
            IncomingHost: _editInHost.Trim(),
            IncomingPort: inPort,
            SmtpHost: _editSmtpHost.Trim(),
            SmtpPort: smtpPort);

        if (_accounts.Count == 0) _accounts.Add(cfg);
        else _accounts[_activeAccountIdx] = cfg;

        SaveAccounts();
        _keyboardOpen = false;
        _focusedField = -1;
        _statusBanner = "Account saved";
        if (!String.IsNullOrWhiteSpace(cfg.Email) && !String.IsNullOrWhiteSpace(cfg.Password))
        {
            StartSyncActiveAccount();
        }
    }

    private void StartSyncActiveAccount()
    {
        if (_accounts.Count == 0)
        {
            _statusBanner = "Add an account first";
            return;
        }

        MailAccountConfig acc = _accounts[_activeAccountIdx];
        _syncing = true;
        _statusBanner = "Checking for mail...";
        Thread t = new(() =>
        {
            (Boolean ok, String status, List<MailMessageItem> fetched) = MailProtocols.FetchRecent(acc, 20);
            if (ok && fetched.Count > 0)
            {
                _messages.RemoveAll(m => m.Folder == "Inbox");
                _messages.InsertRange(0, fetched);
                SaveMessages();
            }

            _statusBanner = status;
            _syncing = false;
        }) { IsBackground = true, Name = "LumosMailSync" };
        t.Start();
    }

    private void ApplyAccountToEditor(MailAccountConfig acc)
    {
        for (Int32 i = 0; i < MailProtocols.Presets.Count; i++)
        {
            if (String.Equals(MailProtocols.Presets[i].Id, acc.ProviderId, StringComparison.OrdinalIgnoreCase))
            {
                _presetIdx = i;
                break;
            }
        }

        _protoIdx = (Int32)acc.Protocol;
        _editEmail = acc.Email;
        _editPassword = acc.Password;
        _editInHost = acc.IncomingHost;
        _editInPort = acc.IncomingPort.ToString();
        _editSmtpHost = acc.SmtpHost;
        _editSmtpPort = acc.SmtpPort.ToString();
    }

    private ref String GetFocusedFieldRef()
    {
        switch (_focusedField)
        {
            case 0: return ref _draftTo;
            case 1: return ref _draftSubject;
            case 2: return ref _draftBody;
            case 10: return ref _editEmail;
            case 11: return ref _editPassword;
            case 12: return ref _editInHost;
            case 13: return ref _editInPort;
            case 14: return ref _editSmtpHost;
            case 15: return ref _editSmtpPort;
            default: return ref _draftBody;
        }
    }

    private void LoadAccounts()
    {
        try
        {
            if (!File.Exists(AccountsFile)) return;
            foreach (String line in File.ReadAllLines(AccountsFile))
            {
                String[] p = line.Split('\t');
                if (p.Length < 8) continue;
                _accounts.Add(new MailAccountConfig(
                    p[0], p[1], p[2], String.Empty,
                    p[3] == "1" ? MailProtocolKind.Pop3 : MailProtocolKind.Imap,
                    p[4], Int32.TryParse(p[5], out Int32 ip) ? ip : 993,
                    p[6], Int32.TryParse(p[7], out Int32 sp) ? sp : 465));
            }
        }
        catch { }
    }

    private void SaveAccounts()
    {
        try
        {
            Directory.CreateDirectory(StoreDir);
            StringBuilder sb = new();
            foreach (MailAccountConfig a in _accounts)
            {
                sb.AppendLine($"{Sanitize(a.Id)}\t{Sanitize(a.ProviderId)}\t{Sanitize(a.Email)}\t{(Int32)a.Protocol}\t{Sanitize(a.IncomingHost)}\t{a.IncomingPort}\t{Sanitize(a.SmtpHost)}\t{a.SmtpPort}");
            }

            File.WriteAllText(AccountsFile, sb.ToString());
        }
        catch { }
    }

    private void LoadMessages()
    {
        try
        {
            if (!File.Exists(MessagesFile)) return;
            foreach (String line in File.ReadAllLines(MessagesFile))
            {
                String[] p = line.Split('\t');
                if (p.Length < 9) continue;
                _messages.Add(new MailMessageItem
                {
                    Id = p[0],
                    Folder = p[1],
                    From = p[2],
                    To = p[3],
                    Subject = p[4],
                    DateLabel = p[5],
                    Unread = p[6] == "1",
                    Starred = p[7] == "1",
                    Body = p[8].Replace("\\n", "\n"),
                    Preview = p[8].Replace("\\n", " ")
                });
            }
        }
        catch { }
    }

    private void SaveMessages()
    {
        try
        {
            Directory.CreateDirectory(StoreDir);
            StringBuilder sb = new();
            foreach (MailMessageItem m in _messages)
            {
                sb.AppendLine($"{Sanitize(m.Id)}\t{Sanitize(m.Folder)}\t{Sanitize(m.From)}\t{Sanitize(m.To)}\t{Sanitize(m.Subject)}\t{Sanitize(m.DateLabel)}\t{(m.Unread ? "1" : "0")}\t{(m.Starred ? "1" : "0")}\t{Sanitize(m.Body).Replace("\n", "\\n")}");
            }

            File.WriteAllText(MessagesFile, sb.ToString());
        }
        catch { }
    }

    private static String Sanitize(String s) => (s ?? String.Empty).Replace('\t', ' ').Replace('\r', ' ');

    public void Dispose() { }
}
