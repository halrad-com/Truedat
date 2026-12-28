using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace Truedat
{
    /// <summary>A portable report. Only the CLI can apply a reviewed backup plan.</summary>
    internal static class DataViewer
    {
        private static string Html(string? text) => WebUtility.HtmlEncode(text ?? "");
        private static string Number(decimal n) => n.ToString("N0", CultureInfo.InvariantCulture);

        private static string Size(decimal bytes)
        {
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB" };
            int i = 0;
            while (bytes >= 1024 && i < units.Length - 1) { bytes /= 1024; i++; }
            return bytes.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[i];
        }

        internal static string Render(DataReport report)
        {
            using var logo = new StreamReader(typeof(DataViewer).Assembly.GetManifestResourceStream("Truedat.logo.svg")!);
            var page = new StringBuilder(Head.Replace("<!-- logo -->", logo.ReadToEnd()));
            var files = report.Files;
            int count = files.Count(f => f.Eligible);
            decimal total = files.Sum(f => (decimal)f.Bytes);
            decimal reclaim = files.Sum(f => f.Eligible ? (decimal)f.Bytes : 0);
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(report.Library ?? ""));
            page.AppendLine($$"""
                <main>
                <p class="label">Library data</p>
                <h1>{{Html(name.Length == 0 ? report.Library ?? "No library selected" : name)}}</h1>
                <p class="path">{{Html(report.Library)}}</p>
                <p>{{Html(report.Reason)}}</p>
                """);
            if (report.Warnings.Count != 0)
            {
                page.Append("<aside><h2>Needs attention</h2><ul>");
                foreach (var warning in report.Warnings)
                    page.Append("<li>").Append(Html(warning)).Append("</li>");
                page.AppendLine("</ul></aside>");
            }

            page.AppendLine($$"""
                <dl class="totals">
                  <div><dt>Files listed</dt><dd>{{Number(files.Count)}}</dd></div>
                  <div><dt>Listed size</dt><dd>{{Size(total)}}</dd></div>
                  <div><dt>Eligible to trim · {{Number(count)}} {{(count == 1 ? "file" : "files")}}</dt><dd>{{Size(reclaim)}}</dd></div>
                </dl>
                <details class="locations" id="locations" open>
                <summary>Locations</summary>
                <p>Installation source &middot; {{Html(report.Install.Source)}} &nbsp; Library state &middot; {{Html(report.State)}}</p>
                <dl>
                """);
            void Location(string label, string? path)
            {
                if (string.IsNullOrEmpty(path)) return;
                page.Append("<div><dt>").Append(label).Append("</dt><dd class=\"path\">")
                    .Append(string.IsNullOrEmpty(path) ? "Undetermined" : Html(path)).AppendLine("</dd></div>");
            }
            Location("Data folder", report.DataFolder);
            Location("Catalog", report.Catalog);
            Location("Store", report.Store);
            if (!string.IsNullOrEmpty(report.ProposedFolder))
                Location("Proposed folder", report.ProposedFolder);
            Location("MusicBee", report.Install.MusicBee);
            Location("Storage", report.Install.Storage);
            Location("TrueDat", report.Install.TrueDat);
            Location("Tools", report.Install.Tools);
            Location("fpcalc override", report.Install.Fpcalc);
            if (report.Install.Downloads != null) Location("Downloads", report.Install.Downloads);
            foreach (var library in report.Install.Libraries) Location("Listed library", library);
            page.AppendLine("</dl></details>");

            page.AppendLine("<section id=\"files\"><h2>Files</h2>");
            if (files.Count == 0)
            {
                page.AppendLine("<p>No files to display for this selection.</p>");
            }
            else
            {
                page.AppendLine("""
                    <div id="filters" hidden>
                      <input type="search" id="search" aria-label="Find files" placeholder="Search names, folders or reasons" autocomplete="off">
                      <label><input type="checkbox" id="eligible"> Eligible only</label>
                      <output id="shown" aria-live="polite"></output>
                    </div>
                    <table aria-label="Library files">
                    <thead><tr><th>File</th><th>Last modified (UTC)</th><th>Size</th><th>Backup review</th></tr></thead>
                    """);
                foreach (var group in files.GroupBy(f => (f.Kind, Folder: Path.GetDirectoryName(f.Path)))
                    .OrderByDescending(g => g.Any(f => f.Eligible))
                    .ThenBy(g => g.Key.Kind, StringComparer.OrdinalIgnoreCase))
                {
                    page.AppendLine($$"""
                        <tbody><tr class="group"><th scope="rowgroup" colspan="4">{{Html(group.Key.Kind)}}
                        <span>{{Number(group.Count())}} &middot; {{Size(group.Sum(f => (decimal)f.Bytes))}} total</span>
                        <small class="path">{{Html(group.Key.Folder)}}</small></th></tr>
                        """);
                    foreach (var file in group.OrderByDescending(f => f.LastWriteUtc).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
                    {
                        string date = file.LastWriteUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                        page.AppendLine($$"""
                            <tr class="{{(file.Eligible ? "trim" : "keep")}}">
                              <th scope="row">{{Html(Path.GetFileName(file.Path))}}</th>
                              <td>{{date}}<span class="mobile"> UTC</span></td>
                              <td>{{Size(file.Bytes)}}<small>{{Number(file.Bytes)}} bytes</small></td>
                              <td><b>{{(file.Eligible ? "Eligible" : "Keep")}}</b><small>{{Html(file.Reason)}}</small></td>
                            </tr>
                            """);
                    }
                    page.AppendLine("</tbody>");
                }
                page.AppendLine("</table>");
            }
            page.AppendLine("</section><section id=\"review\"><h2>Backup cleanup</h2>");
            page.AppendLine(report.Keep == 0
                ? "<p>Keep all backups. A retention count of zero disables trimming.</p>"
                : $"<p>Keep at least the newest {Number(report.Keep)} of each backup type when available. Additional safeguards may protect older copies.</p>");
            page.AppendLine("<p>Only eligible automatic backups can be trimmed. Snapshots and current data stay in place. The preview checks backup structure. It does not test a restore.</p>");
            if (count == 0 || string.IsNullOrWhiteSpace(report.TrimCommand))
            {
                page.AppendLine(count == 0 ? "<p><strong>No eligible backups listed.</strong></p>"
                    : "<p><strong>Cleanup unavailable.</strong> Check the library and warnings, then refresh the report.</p>");
            }
            else
            {
                page.AppendLine($$"""
                    <details class="apply"><summary>Review the PowerShell command</summary>
                    <p>Running this command permanently deletes <strong>{{Number(count)}} eligible
                    {{(count == 1 ? "backup" : "backups")}} ({{Size(reclaim)}})</strong>, including any hidden by filters.
                    Review every eligible file above. To proceed, select and copy the entire command, then run it in PowerShell.</p>
                    <textarea aria-label="PowerShell command" rows="5" readonly spellcheck="false">{{Html(report.TrimCommand)}}</textarea>
                    <button class="copy" type="button" hidden>Copy command</button> <output id="copy-result" aria-live="polite"></output>
                    </details>
                    """);
            }
            return page.Append(Tail).ToString();
        }

        private const string Head = """
            <!doctype html>
            <html lang="en-US">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <title>Library data and backups | TrueDat</title>
            <style>
            :root{color-scheme:light dark;--bg:#faf8f2;--ink:#132d46;--soft:#4a6070;--line:#c8d2d7;--blue:#005fa9;--tint:#e4eff6;--rust:#9f4009;--warm:#fff0dd}
            @media(prefers-color-scheme:dark){
              :root{--bg:#10202e;--ink:#f5f7fa;--soft:#b1c5d4;--line:#405869;--blue:#85ccff;--tint:#1b374f;--rust:#ffb779;--warm:#392716}
            }
            *{box-sizing:border-box}
            body{max-width:1120px;margin:auto;padding:0 4% 4rem;background:var(--bg);color:var(--ink);font:1rem/1.5 "Segoe UI",sans-serif;overflow-wrap:anywhere}
            header,nav,#filters{display:flex;align-items:center;flex-wrap:wrap;gap:1rem}
            header{justify-content:space-between;border-bottom:2px solid var(--ink);padding:1rem 0;margin-bottom:2rem}
            header strong,h1,h2{font-family:Georgia,serif;letter-spacing:-.025em;line-height:1.1}
            header strong{font-size:1.6rem;display:flex;align-items:center;gap:.4rem}
            header svg{display:block;width:2.2rem;height:2.2rem}
            .copy{margin:.7rem 0 0;border:0;border-radius:.3rem;background:var(--blue);color:var(--bg);font:inherit;font-weight:600;padding:.45rem .8rem;cursor:pointer}
            nav{font-size:.93rem}
            a,summary,.label{color:var(--blue)}
            a{text-underline-offset:.25em}
            :focus-visible{outline:3px solid var(--blue);outline-offset:3px}
            h1,h2,p,dl,dd{margin:0}
            h1{font-size:clamp(2rem,5vw,3rem)}
            h2{font-size:1.65rem}
            p,small{color:var(--soft)}
            p{margin-top:.55rem}
            .path,textarea{font: .9rem/1.5 Consolas,monospace}
            .label,dt{font-size:.8rem;font-weight:700;text-transform:uppercase;letter-spacing:.08em}
            .label{margin-bottom:.45rem}
            .totals{display:grid;grid-template-columns:repeat(3,1fr);gap:.7rem;padding:1.2rem 0;margin:1.5rem 0;border-block:1px solid var(--line)}
            .totals dd{font-size:clamp(1.15rem,3vw,1.8rem);font-weight:650;font-variant-numeric:tabular-nums}
            .totals div:last-child,.trim b,aside h2,.apply summary{color:var(--rust)}
            aside,.apply{margin-top:1.2rem;padding:1rem;border-left:4px solid var(--rust);background:var(--warm)}
            aside ul{margin:.6rem 0 0;padding-left:1.3rem}
            summary{cursor:pointer;font-weight:650}
            .locations dl{margin-top:.75rem}
            .locations div{display:grid;grid-template-columns:10rem 1fr;gap:.3rem;padding:.38rem 0;border-top:1px solid var(--line)}
            section{margin-top:2rem}
            #filters{margin:1rem 0}
            [hidden],.mobile{display:none!important}
            input,textarea{border:1px solid var(--soft);background:var(--bg);color:inherit;border-radius:.3rem;accent-color:var(--blue)}
            input[type=search]{width:min(100%,22rem);font:inherit;padding:.5rem .7rem}
            label,input[type=checkbox]{cursor:pointer}
            output{color:var(--soft);font-size:.93rem}
            table{border-collapse:collapse;table-layout:fixed;width:100%;font-size:.94rem;text-align:left;font-variant-numeric:tabular-nums}
            th,td{padding:.7rem;vertical-align:top;border-bottom:1px solid var(--line);text-align:left}
            thead th:first-child{width:35%}
            thead th:nth-child(2){width:19%}
            thead th:nth-child(3){width:16%}
            .group th{background:var(--tint)}
            .group span{font-weight:400;margin-left:.5rem}
            small,small.path{display:block;font-size:.83rem;font-weight:400;margin-top:.18rem}
            .keep b{color:var(--soft)}
            .trim{background:var(--warm)}
            textarea{width:100%;padding:.75rem;margin-top:.75rem;resize:vertical}
            footer{margin-top:2rem;padding-top:1rem;border-top:1px solid var(--line);font-size:.9rem;color:var(--soft)}
            @media(max-width:740px){
              .locations div{grid-template-columns:1fr;gap:0}
              table,tbody,tr,th,td{display:block}
              thead{display:none}
              tr{padding:.55rem 0;border-bottom:1px solid var(--line)}
              .group{padding:0}
              th,td{padding:.22rem .6rem;border:none}
              .mobile{display:inline!important}
              td small{display:inline;margin-left:.5rem}
              .totals{display:block}
              .totals div{display:flex;align-items:baseline;justify-content:space-between;gap:1rem}
            }
            </style>
            </head>
            <body>
            <header><strong><span aria-hidden="true"><!-- logo --></span>TrueDat</strong><nav><a href="#locations">Locations</a><a href="#files">Files</a><a href="#review">Backup cleanup</a></nav></header>
            """;

        private const string Tail = """
            </section>
            </main>
            <footer>This local report shows the files found when it was created. Viewing it changes nothing.</footer>
            <script>
            const copy=document.querySelector('.copy');
            if(copy){
              copy.hidden=false;
              copy.addEventListener('click',async()=>{
                const field=document.querySelector('.apply textarea'),status=document.getElementById('copy-result');
                field.select();
                try{await navigator.clipboard.writeText(field.value);status.textContent='Copied. Review it before running.'}
                catch{status.textContent='Command selected. Press Ctrl+C to copy.'}
              });
            }
            const filters=document.getElementById('filters');
            if(filters){
              filters.hidden=false;
              const search=document.getElementById('search'), eligible=document.getElementById('eligible');
              function filter(){
                const query=search.value.trim().toLowerCase();
                let shown=0;
                for(const group of document.querySelectorAll('tbody')){
                  const matches=group.rows[0].textContent.toLowerCase().includes(query);
                  const before=shown;
                  for(const row of group.querySelectorAll('tr:not(.group)')){
                    row.hidden=(eligible.checked&&!row.classList.contains('trim'))||
                        (!matches&&!row.textContent.toLowerCase().includes(query));
                    if(!row.hidden)shown++;
                  }
                  group.hidden=before===shown;
                }
                document.getElementById('shown').textContent=shown+' shown';
              }
              filters.addEventListener('input',filter);
              filter();
            }
            </script>
            </body></html>
            """;
    }
}
