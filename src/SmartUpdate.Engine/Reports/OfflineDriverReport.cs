using System.Globalization;
using System.Net;
using System.Text;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Engine.Reports;

/// <summary>A portable, script-free report. Only explicitly selected fields leave the inventory.</summary>
public static class OfflineDriverReport
{
    public static string Render(SystemInventory inventory, IReadOnlyList<DriverFinding> findings, string language)
    {
        var lang = language.Split('-', '_')[0].ToLowerInvariant() switch
        {
            "ar" => "ar",
            "fr" => "fr",
            _ => "en"
        };
        string T(string en, string fr, string ar) => lang switch { "ar" => ar, "fr" => fr, _ => en };
        string Status(DriverFindingStatus value) => value switch
        {
            DriverFindingStatus.Missing => T("Missing driver", "Pilote manquant", "تعريف مفقود"),
            DriverFindingStatus.Problem => T("Device problem", "Problème détecté", "مشكلة في الجهاز"),
            DriverFindingStatus.Newer => T("Newer version found", "Version plus récente", "إصدار أحدث متاح"),
            DriverFindingStatus.OfficialOffer => T("Windows Update offer", "Proposition de Windows Update", "توصية من Windows Update"),
            DriverFindingStatus.NoOffer => T("No offer found", "Aucune offre trouvée", "لم يُعثر على تحديث"),
            DriverFindingStatus.Unavailable => T("Source unavailable", "Source indisponible", "المصدر غير متاح"),
            _ => T("Needs review", "À vérifier", "يحتاج إلى مراجعة")
        };

        var title = T("Offline driver report", "Rapport de pilotes hors ligne", "تقرير التعريفات دون اتصال");
        var instructions = T(
            "Open this file on a connected PC. Start with the manufacturer’s support page and match the model, hardware ID and Windows version. Copy the signed driver to the original PC using a USB drive.",
            "Ouvrez ce fichier sur un PC connecté. Sur le site du fabricant, vérifiez le modèle, l’identifiant matériel et la version de Windows. Transférez le pilote signé sur le PC d’origine avec une clé USB.",
            "افتح الملف على حاسوب متصل بالإنترنت. ابدأ بموقع الشركة المصنّعة وتحقق من تطابق الطراز ومعرّف العتاد وإصدار ويندوز. انقل التعريف الموقّع إلى الحاسوب الأصلي بواسطة ذاكرة USB.");
        var note = T(
            "Search results can include incompatible drivers. A Windows Update offer may lack version information. Opening this report does not download or install anything.",
            "Les résultats peuvent inclure des pilotes incompatibles. La version du pilote proposé par Windows Update peut être inconnue. L’ouverture du rapport ne télécharge et n’installe rien.",
            "قد تظهر تعريفات غير متوافقة في نتائج البحث، وقد لا يعرض Windows Update رقم الإصدار. فتح التقرير لا ينزّل أي ملفات ولا يثبّت برامج.");

        var pc = inventory.RawInventory.Hardware;
        var os = inventory.RawInventory.OperatingSystem;
        var timestamp = inventory.CollectedAtUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        var html = new StringBuilder();
        html.AppendLine($"""
            <!doctype html>
            <html lang="{lang}" dir="{(lang == "ar" ? "rtl" : "ltr")}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="referrer" content="no-referrer">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <title>{title} · SmartUpdate</title>
            <style>{Styles}</style>
            </head>
            <body><main>
            <header><strong dir="ltr">SmartUpdate</strong><time dir="ltr">{timestamp}</time></header>
            <h1>{title}</h1>
            <p class="spec"><bdi>{Text($"{pc.Manufacturer} {pc.Model}")}</bdi> &nbsp;·&nbsp;
            <bdi>{Text($"{os.Caption} {os.Build} {os.Architecture}")}</bdi></p>
            <aside>{instructions}</aside>
            <h2>{T("Devices checked", "Périphériques vérifiés", "الأجهزة المفحوصة")} <span>{findings.Count}</span></h2>
            """);

        if (findings.Count == 0)
            html.AppendLine(T("No devices to report.", "Aucun périphérique à afficher.", "لا توجد أجهزة لعرضها."));

        foreach (var finding in findings.OrderBy(Priority))
        {
            var device = finding.Device;
            var problem = finding.Status is DriverFindingStatus.Missing or DriverFindingStatus.Problem;
            var tone = problem ? "warn" : finding.Status is DriverFindingStatus.Newer or DriverFindingStatus.OfficialOffer
                ? "offer" : "neutral";
            // Personal names often appear on paired phones and Bluetooth accessories.
            var displayName = device.PnpClass is "Bluetooth" or "WPD" ||
                device.DeviceInstanceId.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)
                ? device.PnpClass ?? "Bluetooth" : device.Name;
            html.AppendLine($"""
                <article>
                <div class="row"><h3><bdi>{Text(displayName)}</bdi></h3>
                <strong class="{tone}">{Status(finding.Status)}</strong></div>
                <div class="meta">
                """);
            if (device.Driver.ProblemCode is > 0)
                html.Append($"<span>{T("Windows code", "Code Windows", "رمز ويندوز")} <bdi>{device.Driver.ProblemCode}</bdi></span>");
            if (!string.IsNullOrWhiteSpace(device.Driver.Version))
                html.Append($"<span>{T("Installed", "Version installée", "الإصدار المثبّت")} <bdi dir=\"ltr\">{Text(device.Driver.Version)}</bdi></span>");
            if (finding.Status == DriverFindingStatus.Newer && finding.Candidate?.Version is { Length: > 0 } version)
                html.Append($"<span>{T("Available", "Version disponible", "الإصدار المتاح")} <bdi dir=\"ltr\">{Text(version)}</bdi></span>");
            html.AppendLine("</div>");

            // Never fall back to a device instance path, raw WMI metadata or arbitrary source URLs.
            var catalog = finding.CatalogUrl;
            var hasHardwareId = finding.HardwareId is { Length: > 0 } id &&
                id.Count(c => c == '\\') == 1 && DriverDiagnostics.IsSupportLink(catalog) &&
                catalog!.AbsoluteUri == "https://www.catalog.update.microsoft.com/Search.aspx?q=" + Uri.EscapeDataString(id);
            if (hasHardwareId)
                html.AppendLine($"<code dir=\"ltr\">{Text(finding.HardwareId)}</code>");
            html.Append("<nav>");
            if (DriverDiagnostics.IsSupportLink(finding.SupportUrl) &&
                finding.SupportUrl!.Host != "www.catalog.update.microsoft.com")
                Link(html, finding.SupportUrl, T("Manufacturer support", "Assistance du fabricant", "دعم الشركة المصنّعة"));
            if (DriverDiagnostics.IsSupportLink(finding.ComponentUrl) && finding.ComponentUrl != finding.SupportUrl &&
                finding.ComponentUrl!.Host != "www.catalog.update.microsoft.com")
                Link(html, finding.ComponentUrl, T("Component support", "Assistance du composant", "دعم القطعة") +
                    (string.IsNullOrWhiteSpace(finding.ComponentName) ? "" : $" · {Text(finding.ComponentName)}"));
            if (hasHardwareId)
                Link(html, catalog!, "Microsoft Update Catalog");
            html.AppendLine("</nav></article>");
        }
        html.AppendLine($"<footer>{note}</footer></main></body></html>");
        return html.ToString();
    }

    private static int Priority(DriverFinding finding) => finding.Status switch
    {
        DriverFindingStatus.Missing or DriverFindingStatus.Problem =>
            finding.Device.PnpClass is "Net" or "NetworkAdapter" ? 0 : 1,
        DriverFindingStatus.Newer or DriverFindingStatus.OfficialOffer => 2,
        DriverFindingStatus.NoOffer => 4,
        _ => 3
    };

    private static string Text(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : WebUtility.HtmlEncode(value.Trim());

    private static void Link(StringBuilder html, Uri uri, string label) =>
        html.Append($"<a href=\"{Text(uri.AbsoluteUri)}\" target=\"_blank\" rel=\"noreferrer noopener\">{label} <bdi dir=\"ltr\">↗</bdi></a>");

    private const string Styles = """
        *{box-sizing:border-box}body{margin:0;background:#f5f8fd;color:#152641;font:16px/1.55 "Segoe UI",Tahoma,sans-serif}
        main{max-width:900px;margin:36px auto;padding:30px clamp(18px,5vw,52px);background:white;border:1px solid #dfe6ef;border-radius:20px}
        header,.row,.meta,nav{display:flex;flex-wrap:wrap;align-items:baseline;gap:6px 18px}
        header,.row{justify-content:space-between}header{padding-bottom:17px;border-bottom:2px solid #2157d6}
        header strong{color:#2157d6;font-size:19px;letter-spacing:-.6px}
        time,.meta,footer{font-size:14px;color:#52627b}h1{font-size:clamp(26px,4vw,36px);margin:24px 0 3px;line-height:1.25}
        .spec{margin:0 0 22px;color:#475a74}aside{padding:15px 19px;background:#edf4ff;color:#16428e;border-inline-start:4px solid #2866dd}
        h2{font-size:19px;margin:26px 0 0;padding-bottom:9px;border-bottom:1px solid #cdd8e8;break-after:avoid}
        h2 span{color:#2157d6;margin-inline-start:6px}h3{font-size:17px;margin:0}
        article{padding:17px 0 18px;border-bottom:1px solid #e0e7f2;break-inside:avoid;overflow-wrap:anywhere}
        .row strong{border-radius:5px;padding:3px 9px;font-size:13px}.warn{background:#fff1dc;color:#8b4104}
        .offer{background:#e7efff;color:#1348ae}.neutral{background:#eff2f7;color:#445875}
        .meta:not(:empty),code,nav:not(:empty){margin-top:6px}code{display:block;font-size:13px;color:#314a68;text-align:start}
        a{color:#164dc4;font-size:14px;font-weight:600;text-underline-offset:3px}a:focus-visible{outline:2px solid #164dc4}
        footer{margin-top:25px}html[dir=rtl] body{line-height:1.85}
        @media(max-width:920px){main{margin:0;border:none;border-radius:0}}
        @media print{body{background:white;font-size:10pt}main{max-width:none;margin:0;padding:0;border:none}
        article{padding:10px 0}h1{font-size:21pt}a,.meta,code,footer{font-size:9pt}aside{padding:5px 12px}}
        """;
}
