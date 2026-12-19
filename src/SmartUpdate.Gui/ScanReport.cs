using System.Net;
using System.Text;
using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Gui;

/// <summary>Render an offline, printable report from a fixed set of fields, never the raw inventory or log.</summary>
public static class ScanReport
{
    public static string Render(UiScanResult scan, ScanSummary? baseline,
        IEnumerable<ScanChange> changes, IEnumerable<SourceStatusRow> sources)
    {
        static string E(string? value) => WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(value) ? "—" : value);
        var html = new StringBuilder("""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
            <title>SmartUpdate · Device report</title>
            <style>
            *{box-sizing:border-box}body{margin:auto;padding:3% 5%;max-width:1100px;color:#162c47;font:15px/1.5 "Segoe UI",sans-serif}
            header{border-top:5px solid #235ac5;border-bottom:1px solid #cfdbe8;padding:18px 0}
            h1,h2,p{margin:0 0 8px}h2{margin-top:26px;font-size:19px;color:#17449a}
            small{color:#455768}table{width:100%;border-collapse:collapse;text-align:left;table-layout:fixed}
            th{background:#e6efff}td,th{padding:8px;overflow-wrap:anywhere;vertical-align:top;border-bottom:1px solid #dae2ed}
            tr:nth-child(even){background:#f6f9fd}strong{color:#90430a}
            @media print{body{font-size:10pt;padding:0}tr{break-inside:avoid}h2{break-after:avoid}}
            </style></head><body><header><small>SMARTUPDATE &nbsp; / &nbsp; DEVICE REPORT</small>
            """);
        var raw = scan.Inventory.RawInventory;
        html.Append($"<h1>{E(raw.Hardware.Manufacturer)} {E(raw.Hardware.Model)}</h1>")
            .Append($"<p>{E(raw.OperatingSystem.Caption)} · build {E(raw.OperatingSystem.Build)} · BIOS {E(raw.Hardware.BiosVersion)}</p>")
            .Append($"<p>{scan.Inventory.CollectedAtUtc:yyyy-MM-dd HH:mm} UTC · {(scan.LocalOnly ? "Local scan only" : "Full scan")} · ")
            .Append($"{scan.Inventory.QualityReport.TotalDevices} devices · {raw.Applications.Count} app entries · {scan.Findings.Count} findings</p></header>");
        if (scan.Inventory.CollectionWarnings.Count > 0)
            html.Append("<p><strong>Partial inventory. Inaccessible records may be absent.</strong></p>");

        void Table(string title, string[] columns, IEnumerable<string?[]> rows)
        {
            html.Append($"<h2>{E(title)}</h2><table><thead><tr>");
            foreach (var label in columns) html.Append($"<th>{E(label)}</th>");
            html.Append("</tr></thead><tbody>");
            int count = 0;
            foreach (var row in rows)
            {
                count++;
                html.Append("<tr>");
                foreach (var cell in row) html.Append($"<td>{E(cell)}</td>");
                html.Append("</tr>");
            }
            if (count == 0) html.Append($"<tr><td colspan=\"{columns.Length}\">No entries recorded.</td></tr>");
            html.Append("</tbody></table>");
        }

        Table("Sources", ["Source", "Result"], sources.Select(s => new[] { s.Source, s.Status }));
        Table("Health checks", ["Item", "Observation", "Next step"],
            scan.Findings.Select(f => new[] { f.Item, f.Evidence, f.NextStep }));
        if (baseline != null)
        {
            if (baseline.Partial || scan.Inventory.CollectionWarnings.Count > 0)
                html.Append("<p>Some presence changes were omitted because inventory was incomplete.</p>");
            Table($"Changes since {baseline.Date:u}", ["Category", "Item", "Change", "Before", "After"],
                changes.Select(c => new[] { c.Category, c.Item, c.Change, c.Before, c.After }));
        }
        if (!scan.LocalOnly)
            Table("Application updates for review", ["Application", "Installed", "Available", "Source"],
                scan.ApplicationDiscovery.Candidates.Select(a => new[] { a.Name, a.ReportedInstalledVersion, a.Version, a.Source }));
        Table("Devices", ["Device", "Class", "Driver provider", "Version", "Status"],
            scan.Inventory.NormalizedInventory.Devices.Select(d => new[] { d.Name, d.PnpClass, d.Driver.Provider,
                d.Driver.Version, d.Driver.ProblemCode is > 0 ? $"Code {d.Driver.ProblemCode}" : d.Driver.Status }));
        Table("Installed software", ["Application", "Publisher", "Version", "Architecture"],
            raw.Applications.Select(a => new[] { a.Name, a.Publisher, a.Version, a.Architecture }));
        return html.Append("<p><small>Contains local software and hardware information. Review before sharing.</small></p></body></html>").ToString();
    }
}
