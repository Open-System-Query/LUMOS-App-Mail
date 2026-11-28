using LUMOS.Sdk;
using LUMOS.UI;
using LUMOS.Core;

namespace LUMOS.App.Mail;

public static class AppModule
{
    public static readonly LumosAppManifest Manifest = new(
        Id: "mail",
        DisplayName: "Mail",
        Version: "1.0.0",
        Category: "Communication",
        BrandHex: "#1D5FD1",
        IconGlyph: LumuiDesignTokens.Glyphs.Envelope,
        RequiredPermissions: [LumosPermission.HardwareNetwork, LumosPermission.StorageFiles]);

    public static void Register() =>
        LumosAppRegistry.Register(Manifest, static (ctx, _) => new LumosMailApp(ctx));
}
