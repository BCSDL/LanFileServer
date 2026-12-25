using System.Text.Encodings.Web;

namespace LanFileServer;

/// <summary>
/// Generates the small HTML pages served directly by the local backend.
/// </summary>
public static class HtmlPages
{
    /// <summary>Returns the public landing page shown at the service root.</summary>
    public static string Home()
    {
        return """
<!DOCTYPE html>
<html lang="zh-CN" data-theme="auto">
<head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>局域网安全文件访问</title>
    <style>
        body { margin: 0; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "Microsoft YaHei", sans-serif; background: #f7f8fa; color: #1f2933; }
        main { max-width: 860px; margin: 0 auto; padding: 32px 20px; }
        h1 { font-size: 28px; margin: 0 0 12px; }
        p { color: #596579; line-height: 1.7; }
        a { color: #0f766e; font-weight: 650; }
        .panel { background: #fff; border: 1px solid #dfe3e8; border-radius: 8px; padding: 18px; margin-top: 18px; }
        code { background: #eef2f6; border-radius: 4px; padding: 2px 6px; }
    </style>
</head>
<body>
    <main>
        <h1>局域网安全文件访问服务</h1>
        <p>普通用户可以通过临时分享二维码访问结果文件；已配对客户端可以浏览、缓存或下载授权目录中的文件。</p>
        <div class="panel">
            <p><a href="/admin">进入本地管理程序</a></p>
            <p>客户端发现接口：<code>/api/device</code></p>
            <p>文件访问接口：<code>/api/files</code>、<code>/api/download</code></p>
        </div>
    </main>
</body>
</html>
""";
    }

    /// <summary>Returns the browser page for a temporary share link.</summary>
    public static string TempShare(TempShare share)
    {
        string rows = string.Join("", share.Items.Select((item, index) =>
        {
            string name = TempShareItemDisplayName(item);
            string href = $"/share/{Uri.EscapeDataString(share.Id)}/download?key={Uri.EscapeDataString(share.Key)}&item={index}";
            string encodedName = HtmlEncoder.Default.Encode(name);
            string encodedHref = HtmlEncoder.Default.Encode(href);
            return $"""
            <li>
                <label class="item-select" for="share-item-{index}">
                    <input id="share-item-{index}" class="item-check" type="checkbox" name="item" value="{index}" data-url="{encodedHref}" checked>
                    <span>{encodedName}</span>
                </label>
                <a href="{encodedHref}">下载</a>
            </li>
            """;
        }));
        string downloadAll = share.Items.Count > 1
            ? $"""<a class="download-all" href="/share/{Uri.EscapeDataString(share.Id)}/download-all?key={Uri.EscapeDataString(share.Key)}">全部打包 ZIP</a>"""
            : "";
        int remainingDownloads = Math.Max(share.MaxDownloads - share.DownloadCount, 0);

        return $$"""
<!DOCTYPE html>
<html lang="zh-CN" data-theme="auto">
<head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>{{HtmlEncoder.Default.Encode(share.Name)}}</title>
    <style>
        body { margin: 0; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "Microsoft YaHei", sans-serif; background: #f7f8fa; color: #1f2933; }
        main { max-width: 820px; margin: 0 auto; padding: 28px 18px; }
        h1 { font-size: 24px; margin: 0 0 8px; overflow-wrap: anywhere; }
        .muted { color: #667085; }
        .actions { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; margin-top: 16px; }
        .select-all, .item-select { display: flex; align-items: center; gap: 10px; min-width: 0; }
        .select-all { min-height: 38px; }
        input[type="checkbox"] { width: 18px; height: 18px; margin: 0; accent-color: #0f766e; flex: 0 0 auto; }
        button, .download-all { min-height: 38px; border: 1px solid #0f766e; border-radius: 6px; padding: 0 13px; font: inherit; font-weight: 650; cursor: pointer; }
        button { background: #0f766e; color: #fff; }
        button:disabled { border-color: #cbd2dc; background: #e7ebf0; color: #7b8794; cursor: default; }
        ul { list-style: none; padding: 0; margin: 14px 0 0; border: 1px solid #dfe3e8; border-radius: 8px; overflow: hidden; background: #fff; }
        li { display: flex; align-items: center; justify-content: space-between; gap: 16px; padding: 12px 14px; border-bottom: 1px solid #edf0f3; }
        li:last-child { border-bottom: 0; }
        a { color: #0f766e; font-weight: 650; text-decoration: none; white-space: nowrap; }
        .download-all { display: inline-flex; align-items: center; background: #fff; }
        #zip-selected { background: transparent; color: #0f766e; }
        #zip-selected[hidden] { display: none; }
        .item-select span { word-break: break-all; }
        .receipt { display:flex; flex-wrap:wrap; gap:8px 16px; align-items:center; font-size:14px; margin-top:14px; }
        .receipt strong { color:#09695e; border-inline-start:3px solid #119584; padding-inline-start:8px; }
        .actions { padding-block:12px; border-block:1px solid #c6cdd4; }
        li a { padding:10px 4px; }
        :focus-visible { outline:3px solid #2684bd; outline-offset:2px; }
        @media (prefers-color-scheme: dark) { .receipt strong { color:#82dfcf; } .actions { border-color:#384453; } }
        #selection-status { margin-left: auto; }
        @media (max-width: 560px) { #selection-status { width: 100%; margin-left: 0; } li { align-items: flex-start; } }
        @media (prefers-color-scheme: dark) {
            body { background: #101418; color: #e7edf3; color-scheme: dark; }
            ul, .download-all { background: #171c22; border-color: #384453; }
            li { border-color: #384453; }
            a, #zip-selected { color: #5eead4; }
            .muted { color: #b0bccb; }
            button:disabled { background: #252c34; color: #9aa7b5; border-color: #384453; }
        }
    </style>
</head>
<body>
    <main>
        <h1>{{HtmlEncoder.Default.Encode(share.Name)}}</h1>
        <div class="receipt"><strong>只读取件</strong><span>{{share.Items.Count}} 个项目</span><span>剩余 {{remainingDownloads}} 次</span></div>
        <p class="muted">截止 {{share.ExpiresAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}} · 每个 ZIP 计 1 次</p>
        <form method="post" action="/share/{{Uri.EscapeDataString(share.Id)}}/download-selected?key={{Uri.EscapeDataString(share.Key)}}">
        <div class="actions">
            <label class="select-all"><input id="select-all" type="checkbox" aria-label="选择本页全部文件" checked>全选</label>
            <button id="download-selected" type="button">直接下载所选</button>
            <button id="zip-selected" type="submit" hidden>打包所选 ZIP</button>
            {{downloadAll}}
            <span id="selection-status" role="status" class="muted"></span>
        </div>
        <ul>
            {{rows}}
        </ul>
        </form>
    </main>
    <script>
        const remainingDownloads = {{remainingDownloads}};
        const itemChecks = [...document.querySelectorAll('.item-check')];
        const selectAll = document.getElementById('select-all');
        const downloadSelected = document.getElementById('download-selected');
        const zipSelected = document.getElementById('zip-selected');
        const zipAll = document.querySelector('.download-all');
        const selectionStatus = document.getElementById('selection-status');

        function updateSelection() {
            const selectedCount = itemChecks.filter(item => item.checked).length;
            selectAll.checked = selectedCount === itemChecks.length;
            selectAll.indeterminate = selectedCount > 0 && selectedCount < itemChecks.length;
            downloadSelected.disabled = selectedCount === 0 || selectedCount > remainingDownloads;
            zipSelected.hidden = !selectAll.indeterminate;
            if (zipAll) zipAll.style.display = selectAll.checked ? '' : 'none';
            downloadSelected.textContent = `直接下载所选 (${selectedCount})`;
            selectionStatus.textContent = selectedCount > remainingDownloads
                ? '逐项下载次数不足，可打包下载'
                : `已选 ${selectedCount} / ${itemChecks.length} 项`;
        }

        selectAll.addEventListener('change', () => {
            for (const item of itemChecks) item.checked = selectAll.checked;
            updateSelection();
        });

        for (const item of itemChecks) item.addEventListener('change', updateSelection);

        downloadSelected.addEventListener('click', () => {
            const selected = itemChecks.filter(item => item.checked);
            if (selected.length === 0) return;
            if (selected.length > remainingDownloads) {
                alert(`剩余下载次数只有 ${remainingDownloads} 次，请减少选择数量。`);
                return;
            }

            for (const item of selected) {
                const anchor = document.createElement('a');
                anchor.href = item.dataset.url;
                anchor.hidden = true;
                document.body.appendChild(anchor);
                anchor.click();
                anchor.remove();
            }

            selectionStatus.textContent = `已向浏览器请求 ${selected.length} 个下载`;
        });

        updateSelection();
    </script>
</body>
</html>
""";
    }

    private static string TempShareItemDisplayName(FileSelection item)
    {
        if (!string.IsNullOrWhiteSpace(item.PhysicalPath))
        {
            string name = Path.GetFileName(item.PhysicalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrWhiteSpace(name) ? item.Path : name;
        }

        return string.IsNullOrWhiteSpace(item.Path) ? "/" : item.Path;
    }

    /// <summary>Returns the local admin page used by non-technical operators.</summary>
    public static string Admin()
    {
        return """
<!DOCTYPE html>
<html lang="zh-CN" data-theme="auto">
<head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>LanFileServer 管理程序</title>
    <style>
        :root {
            --bg: #f6f7f9; --panel: #fff; --line: #d9dee7; --row-line: #edf0f3;
            --text: #1f2933; --muted: #667085; --accent: #0f766e; --danger: #b42318;
            --soft: #ecfdf3; --control: #fff; --control-disabled: #f2f4f7;
            --control-disabled-text: #98a2b3; --header-bg: #f2f4f7; --header-text: #475467;
            --danger-bg: #fff1f0; --danger-line: #f1b7b2; --drop-bg: #fafbfc;
            --drop-line: #98a2b3; --link: #155eef; --qr-bg: #fff; color-scheme: light;
        }
        :root[data-theme="dark"] {
            --bg: #101418; --panel: #171c22; --line: #303844; --row-line: #27313b;
            --text: #e7edf3; --muted: #9aa7b5; --accent: #2dd4bf; --danger: #fda29b;
            --soft: #123a34; --control: #111820; --control-disabled: #202832;
            --control-disabled-text: #778494; --header-bg: #202832; --header-text: #c6d0dc;
            --danger-bg: #3a1717; --danger-line: #7f2b2b; --drop-bg: #111820;
            --drop-line: #526273; --link: #8ab4ff; --qr-bg: #fff; color-scheme: dark;
        }
        @media (prefers-color-scheme: dark) {
            :root[data-theme="auto"] {
                --bg: #101418; --panel: #171c22; --line: #303844; --row-line: #27313b;
                --text: #e7edf3; --muted: #9aa7b5; --accent: #2dd4bf; --danger: #fda29b;
                --soft: #123a34; --control: #111820; --control-disabled: #202832;
                --control-disabled-text: #778494; --header-bg: #202832; --header-text: #c6d0dc;
                --danger-bg: #3a1717; --danger-line: #7f2b2b; --drop-bg: #111820;
                --drop-line: #526273; --link: #8ab4ff; --qr-bg: #fff; color-scheme: dark;
            }
        }
        * { box-sizing: border-box; }
        body { margin: 0; background: var(--bg); color: var(--text); font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "Microsoft YaHei", sans-serif; font-size: 14px; }
        header { background: var(--panel); border-bottom: 1px solid var(--line); padding: 14px 18px; display: flex; justify-content: space-between; align-items: center; gap: 12px; flex-wrap: wrap; }
        h1 { margin: 0; font-size: 18px; }
        h2 { margin: 0 0 12px; font-size: 15px; }
        main { max-width: 1240px; margin: 0 auto; padding: 16px; display: grid; grid-template-columns: minmax(0, 1fr); gap: 12px; }
        main .panel, main .grid, main .two-col { min-width: 0; }
        #device-info { overflow-wrap: anywhere; }
        .grid { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; }
        .panel { background: var(--panel); border: 1px solid var(--line); border-radius: 8px; padding: 14px; }
        .row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; margin-bottom: 8px; }
        input, select { height: 34px; border: 1px solid var(--line); border-radius: 6px; padding: 0 9px; min-width: 160px; background: var(--control); color: var(--text); }
        input[type="checkbox"] { min-width: auto; height: auto; }
        button { min-height: 34px; border: 1px solid var(--line); border-radius: 6px; padding: 0 11px; background: var(--control); color: var(--text); cursor: pointer; }
        button:hover:not(:disabled) { border-color: var(--drop-line); }
        button:disabled { color: var(--control-disabled-text); background: var(--control-disabled); cursor: not-allowed; }
        .primary { background: var(--accent); border-color: var(--accent); color: #fff; }
        .danger { border-color: var(--danger-line); background: var(--danger-bg); color: var(--danger); }
        .muted { color: var(--muted); }
        .status { min-height: 22px; color: var(--muted); }
        .ok { color: var(--accent); }
        .err { color: var(--danger); }
        table { width: 100%; border-collapse: collapse; table-layout: fixed; }
        th, td { border-bottom: 1px solid var(--row-line); padding: 8px; text-align: left; vertical-align: middle; word-break: break-all; }
        th { background: var(--header-bg); color: var(--header-text); font-size: 12px; }
        tr.selected td { background: var(--soft); }
        .table-wrap { overflow: auto; border: 1px solid var(--line); border-radius: 8px; }
        .name-btn { border: 0; background: transparent; color: var(--link); padding: 0; min-height: 0; text-align: left; white-space: normal; text-decoration: underline; }
        .qr { width: 220px; height: 220px; image-rendering: pixelated; border: 1px solid var(--line); border-radius: 8px; background: var(--qr-bg); padding: 8px; }
        .pair-qr-panel { max-width: 560px; }
        .pair-qr { width: min(520px, 100%); height: auto; aspect-ratio: 1; padding: 12px; }
        .qr-action-row { margin-top: 8px; }
        .two-col { display: grid; grid-template-columns: 260px 1fr; gap: 12px; align-items: start; }
        .pairing-layout { grid-template-columns: minmax(300px, 0.95fr) minmax(450px, 1.05fr); }
        .pair-requests-wrap { overflow: visible; }
        .pair-requests-wrap table { table-layout: auto; }
        .pair-requests-wrap :is(th,td):not(:first-child) { width: 1% !important; white-space: nowrap; }
        .pair-requests-wrap th:first-child, .pair-requests-wrap td:first-child { word-break: normal; overflow-wrap: anywhere; }
        .pair-requests-wrap th:nth-child(2), .pair-requests-wrap td:nth-child(2) { width: 96px; word-break: normal; }
        .pair-requests-wrap th:nth-child(3), .pair-requests-wrap td:nth-child(3) { width: 168px; }
        .pair-requests-wrap td:last-child { word-break: normal; }
        .pair-requests-wrap button { margin: 2px 4px 2px 0; }
        .filters { display: grid; grid-template-columns: repeat(auto-fit, minmax(104px, 1fr)); gap: 6px; margin-bottom: 8px; }
        .filters input, .filters select, .filters button { min-width: 0; width: 100%; }
        .compact-filters { grid-template-columns: repeat(auto-fit, minmax(112px, 1fr)); }
        .pager { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; margin-top: 8px; color: var(--muted); }
        .drop-zone { border: 1px dashed var(--drop-line); border-radius: 8px; padding: 10px 12px; color: var(--muted); background: var(--drop-bg); cursor: pointer; }
        .drop-zone.dragging { border-color: var(--accent); background: var(--soft); color: var(--accent); }
        #share-result:not(:empty) { display: flex; align-items: center; gap: 18px; flex-wrap: wrap; margin-bottom: 16px; overflow-wrap: anywhere; }
        #share-result p { margin: 0; max-width: 100%; }
        #share-result .qr { order: -1; width: min(300px, 100%); height: auto; aspect-ratio: 1; }
        .share-table-wrap { overflow: auto; }
        .compact-table th, .compact-table td { padding: 6px 8px; }
        .share-title, .share-path { display: block; max-width: 100%; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; word-break: normal; }
        #temp-shares .pickup-state { display:inline-block; font-size:12px; margin:3px 0; border-inline-start:3px solid currentColor; padding-inline-start:6px; }
        #temp-shares .available { color:var(--accent, #12786b); }
        #temp-shares a:not([href]) { color:inherit; text-decoration:none; }
        th.sortable { cursor: pointer; user-select: none; }
        [hidden] { display: none !important; }
        .modal-backdrop { position: fixed; inset: 0; z-index: 50; display: flex; align-items: center; justify-content: center; padding: 24px; background: rgba(5, 10, 15, 0.72); }
        .modal { width: min(960px, 100%); max-height: min(88vh, 840px); overflow: hidden; background: var(--panel); border: 1px solid var(--line); border-radius: 8px; box-shadow: 0 18px 52px rgba(0, 0, 0, 0.28); display: flex; flex-direction: column; }
        .modal-header { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding: 12px 14px; border-bottom: 1px solid var(--line); }
        .modal-header h2 { margin: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
        .modal-body { padding: 14px; overflow: auto; }
        .modal-body img { display: block; max-width: 100%; max-height: 72vh; margin: 0 auto; object-fit: contain; background: var(--qr-bg); }
        .modal-body iframe { width: 100%; height: 72vh; border: 0; background: var(--qr-bg); }
        .modal-body pre { margin: 0; white-space: pre-wrap; word-break: break-word; font-family: Consolas, "Cascadia Mono", monospace; font-size: 13px; line-height: 1.55; }
        .access-grid { grid-template-columns: minmax(0, 1fr); }
        .table-select { width: 100%; min-width: 0; }
        .client-actions { display: flex; gap: 5px; flex-wrap: wrap; }
        .client-root-editor { margin-top: 12px; padding-top: 12px; border-top: 1px solid var(--line); }
        #transfer-tools { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; margin-bottom: 10px; }
        #transfer-tools input { flex: 1 1 160px; min-width: 0; max-width: 330px; }
        #transfer-tools select { min-width: 0; width: auto; }
        #transfer-stats { margin-left: auto; color: var(--muted); }
        #storage-list { display: grid; gap: 10px; }
        .storage-line { display: grid; grid-template-columns: minmax(110px, 1fr) minmax(140px, 2fr) minmax(175px, auto) 90px; align-items: center; gap: 10px; }
        .storage-line strong { overflow-wrap: anywhere; }
        .storage-line progress { width: 100%; height: 12px; accent-color: var(--accent); }
        .storage-line.low { color: var(--danger); }
        .storage-line.low progress { accent-color: var(--danger); }
        @media (max-width: 650px) {
            .storage-line { grid-template-columns: minmax(0, 1fr) auto; gap: 5px; }
            .storage-line progress { grid-row: 2; grid-column: 1/-1; }
            .storage-line small { grid-column: 1/-1; }
        }
        #transfer-table progress { display: block; width: 100%; height: 7px; accent-color: var(--accent); margin: 5px 0; }
        #transfer-table small { display: block; color: var(--muted); }
        #transfer-table .failed { color: var(--danger); }
        #transfer-table .done { color: var(--accent); }
        @media (max-width: 760px) {
            #transfer-table thead { display: none; }
            #transfer-table tr { display: grid; grid-template-columns: minmax(0, 1fr) auto; border-bottom: 1px solid var(--line); }
            #transfer-table td { border: 0; padding: 5px 8px; }
            #transfer-table td:nth-child(3), #transfer-table td[colspan] { grid-column: 1 / -1; }
            #transfer-table td:nth-child(even) { text-align: right; }
        }
        .client-root-editor h2 { margin-bottom: 8px; }
        .client-root-editor label { display: inline-flex; align-items: center; gap: 7px; }
        .client-root-editor table input[type="checkbox"] { display: block; margin: 0 auto; }
        .security-grid { display: grid; grid-template-columns: repeat(3, minmax(220px, 1fr)); gap: 10px; }
        .field { display: flex; flex-direction: column; gap: 5px; min-width: 0; }
        .field label { color: var(--muted); font-size: 13px; }
        .field input, .field select, .field textarea { width: 100%; min-width: 0; }
        .field textarea { min-height: 76px; resize: vertical; font: inherit; border-radius: 6px; border: 1px solid var(--line); background: var(--control); color: var(--text); padding: 8px; }
        .security-checks { display: flex; flex-wrap: wrap; gap: 16px; margin: 12px 0; }
        .security-checks label { display: inline-flex; align-items: center; gap: 7px; }
        .config-preview { max-height: 360px; overflow: auto; padding: 12px; border: 1px solid var(--line); border-radius: 6px; background: var(--input); white-space: pre-wrap; word-break: break-word; }
        header, nav { padding-inline: max(16px, calc((100% - 1208px) / 2)); }
        header h1 { overflow-wrap: anywhere; }
        header h1 span { font-size: 14px; font-weight: 500; margin-left: 8px; }
        header input, header select { min-width: 0; }
        #theme-mode { width: 85px; }
        nav { display: flex; position: sticky; top: 0; z-index: 5; background: var(--panel); border-bottom: 1px solid var(--line); gap: 10px; }
        nav button { border: 0; border-radius: 0; border-bottom: 3px solid transparent; background: transparent; color: var(--muted); min-height: 46px; font-size: 14px; }
        nav button[aria-current], nav button[aria-current]:hover:not(:disabled) { border-color: var(--accent); color: var(--accent); font-weight: 600; }
        nav span:not(:empty) { font-size: 12px; margin-left: 4px; padding: 2px 5px; color: var(--accent); background: var(--soft); border-radius: 4px; }
        #status:empty { display: none; }
        #status, #current-path, #pair-code, #release { overflow-wrap: anywhere; }
        #status { padding: 8px 12px; border-inline-start: 3px solid currentColor; background: var(--panel); }
        #review-block { margin-bottom: 18px; }
        .file-header h2 { margin: 0 6px 0 0; }
        #file-workspace .name-btn { text-decoration: none; }
        #file-workspace .name-btn:hover { text-decoration: underline; }
        .file-header select { min-width: 0; max-width: 100%; }
        #selection-count { margin-left: auto; }
        #share-options { margin: 10px 0; }
        #share-options summary { color:var(--link); cursor:pointer; width: fit-content; }
        #share-options .row, #release { margin-top: 10px; }
        .update-controls label { display: flex; align-items: center; }
        #update-channel, #temp-share-name { flex: 1 1 240px; }
        #update-enabled { appearance: none; width: 36px; height: 20px; padding: 2px; background: var(--muted); border-radius: 12px; cursor: pointer; }
        #update-enabled::before { content: ""; display: block; width: 14px; height: 14px; border-radius: 50%; background: white; }
        #update-enabled:checked { background: #0f766e; }
        #update-enabled:checked::before { transform: translateX(16px); }
        .drop-zone { margin-bottom: 10px; }
        input[type="checkbox"] { accent-color: var(--accent); }
        tbody tr:hover { background: var(--drop-bg); }
        button.primary:not(:disabled) { background: #0f766e; border-color: #0f766e; color: white; }
        button.primary:hover:not(:disabled) { background: #115e59; }
        #root-select { max-width: min(310px, 100%); }
        #files .name-btn { overflow-wrap: anywhere; }
        @media (max-width: 900px) {
            nav { display: grid; grid-template-columns: repeat(3, 1fr); gap: 0; padding: 0; }
            nav button { min-height: 38px; padding: 2px; }
            header .row { width: 100%; }
            header #theme-mode, header #save-token, #parent, #refresh { flex: none; }
            header #token { flex: 1 1 80px; }
            main { padding: 10px; }
            .panel { padding: 12px; }
            :is(.row, .pager) button { flex: 0 1 auto; }
            .file-header #root-select { flex: 1 1 110px; max-width: 100%; }
            #selection-count { margin-left: 0; }
            .file-header select:not(#root-select) { flex: 1 1 24%; }
            #update-enabled { flex: none; }
            #transfer-filter { max-width: 100%; }
        }
        @media (max-width: 720px) {
            header { padding: 10px; gap: 8px; }
            .file-header #selection-count { width: 100%; }
            #file-workspace tr:not(:has([colspan])) > :nth-child(3),
            #file-workspace tr:not(:has([colspan])) > :nth-child(5) { display: none; }
            #file-workspace th:nth-child(4) { width: 84px !important; }
            .pair-requests-wrap :is(thead, td[colspan]) { display: none; }
            .pair-requests-wrap tr { display: grid; grid-template-columns: minmax(0,1fr) auto; }
            .pair-requests-wrap tr td:last-child { display: block; grid-column: 1/-1; width: auto !important; white-space: normal; }
            .pair-requests-wrap tr td:nth-child(2) { width: auto !important; }
            :is([data-view="access"], [data-view="shares"], [data-view="activity"]) .table-wrap table { min-width: 670px; }
        }
        @media (max-width: 900px) { .grid, .two-col { grid-template-columns: minmax(0, 1fr); } header { align-items: stretch; } input, select, button { flex: 1 1 130px; min-width: 0; } }
        @media (max-width: 900px) { .security-grid { grid-template-columns: 1fr; } }
    </style>
</head>
<body>
<header>
    <h1>LanFileServer <span class="muted" id="workspace-name">管理程序</span></h1>
    <div class="row" style="margin:0">
        <select id="theme-mode" title="主题模式">
            <option value="auto">自动</option>
            <option value="dark">黑夜</option>
            <option value="light">白天</option>
        </select>
        <input id="token" type="password" placeholder="管理密钥" aria-label="管理密钥">
        <button id="save-token">保存密钥</button>
        <a href="/">首页</a>
    </div>
</header>
<nav aria-label="管理功能">
    <button data-tab="files" aria-current="page">文件管理</button>
    <button data-tab="access">共享授权<span id="review-count"></span></button>
    <button data-tab="pair">设备配对<span id="pair-count"></span></button>
    <button data-tab="shares">临时分享</button>
    <button data-tab="activity">传输日志<span id="transfer-count"></span></button>
    <button data-tab="settings">系统设置<span id="update-badge"></span></button>
</nav>
<main>
    <div class="status" id="status" role="status"></div>
    <section class="panel" data-view="settings" hidden>
        <h2>设备设置</h2>
        <div class="row">
            <div class="field"><label for="server-name">设备名称</label><input id="server-name"></div>
            <div class="field"><label for="default-pickup-title">默认取件名称</label><input id="default-pickup-title" maxlength="80" placeholder="文件取件"></div>
            <button id="save-device" class="primary">保存设备设置</button>
            <span id="device-info" class="muted"></span>
        </div>
    </section>

    <section class="panel" data-view="settings" hidden>
        <div class="row"><h2 style="margin:0">版本更新</h2><span id="server-version" class="muted"></span></div>
        <div class="row update-controls">
            <label><input type="checkbox" role="switch" id="update-enabled"> 每天自动检查</label>
            <input type="url" id="update-channel" aria-label="自定义 HTTPS 清单" maxlength="512" placeholder="自定义 HTTPS 清单，留空使用官方 GitHub">
            <button id="save-updates" class="primary" disabled>保存渠道</button>
            <button id="check-updates" disabled>立即检查</button>
        </div>
        <div id="update-state" class="muted" role="status"></div>
        <div class="row" id="release" hidden>
            <a id="release-page" target="_blank" rel="noreferrer noopener"></a>
            <button id="skip-update">跳过此版</button>
        </div>
    </section>

    <section class="panel" data-view="settings" hidden>
        <h2>网络部署与零信任</h2>
        <div class="security-grid">
            <div class="field"><label for="deployment-mode">部署模式</label><select id="deployment-mode"><option value="lan">局域网</option><option value="publicdirect">公网直连</option><option value="reverseproxy">反向代理</option></select></div>
            <div class="field proxy-field"><label for="proxy-provider">反向代理</label><select id="proxy-provider"><option value="caddy">Caddy</option><option value="iis">IIS</option><option value="nginx">Nginx</option><option value="custom">自定义代理</option></select></div>
            <div class="field"><label for="public-https-url">HTTPS 公网基础地址</label><input id="public-https-url" placeholder="https://files.example.com"></div>
            <div class="field direct-cert-field"><label for="https-mode">本机 HTTPS 证书</label><select id="https-mode"><option value="selfsigned">本机自签名</option><option value="pfx">PFX 正式证书</option><option value="disabled">关闭本机 HTTPS</option></select></div>
            <div class="field direct-cert-field"><label for="https-port">本机 HTTPS 端口</label><input id="https-port" type="number" min="1" max="65535"></div>
            <div class="field pfx-field"><label for="pfx-path">PFX 证书路径</label><input id="pfx-path" placeholder="C:\Certificates\server.pfx"></div>
            <div class="field pfx-field"><label for="pfx-password">PFX 密码（留空保持不变）</label><input id="pfx-password" type="password" autocomplete="new-password"></div>
            <div class="field pfx-field"><label><input id="clear-pfx-password" type="checkbox">清除已保存的 PFX 密码</label></div>
            <div class="field"><label for="admin-access-mode">管理页面范围</label><select id="admin-access-mode"><option value="localonly">仅本机</option><option value="trustednetworks">本机和受信任私有网段</option></select></div>
            <div class="field admin-network-field"><label for="trusted-admin-networks">管理员网段 CIDR，每行一个</label><textarea id="trusted-admin-networks" placeholder="192.168.10.0/24"></textarea></div>
            <div class="field proxy-field"><label for="trusted-proxies">可信代理 IP，每行一个</label><textarea id="trusted-proxies" placeholder="127.0.0.1&#10;::1"></textarea></div>
            <div class="field"><label for="allowed-hosts">额外允许 Host，每行一个</label><textarea id="allowed-hosts" placeholder="files-backup.example.com"></textarea></div>
            <div class="field"><label for="allowed-origins">允许跨域 HTTPS Origin，每行一个</label><textarea id="allowed-origins" placeholder="https://app.example.com"></textarea></div>
            <div class="field"><label for="token-lifetime">客户端 token 有效天数</label><input id="token-lifetime" type="number" min="1" max="3650"></div>
            <div class="field"><label for="max-upload-gib">单次上传上限（GiB）</label><input id="max-upload-gib" type="number" min="0.001" max="1024" step="0.1"></div>
        </div>
        <div class="security-checks">
            <label><input id="enable-http" type="checkbox">启用本机 HTTP</label>
            <label><input id="enable-https" type="checkbox">启用本机 HTTPS</label>
            <label><input id="require-remote-https" type="checkbox">远程请求强制 HTTPS</label>
            <label><input id="enable-rate-limit" type="checkbox">启用请求限流</label>
        </div>
        <div class="row">
            <button id="save-network-security" class="primary">保存安全配置</button>
            <button id="show-proxy-config" class="proxy-field">生成代理配置</button>
            <span class="muted">网络监听、证书和防火墙变化需要重新安装或重启服务。</span>
        </div>
        <pre id="proxy-config" class="config-preview" hidden></pre>
    </section>

    <section class="grid access-grid" data-view="access" hidden>
        <div class="panel">
            <h2>共享路径</h2>
            <div class="row">
                <input id="root-name" placeholder="显示名称">
                <input id="root-path" placeholder="例如 D:\AndroidShare">
                <select id="root-permission">
                    <option value="readonly">只读</option>
                    <option value="readwrite">读写</option>
                </select>
                <button id="pick-root-folder" hidden>选择文件夹</button>
                <button id="add-root" class="primary">添加路径</button>
            </div>
            <div id="root-drop" class="drop-zone" hidden>点击这里选择权限和文件夹，或拖入/粘贴包含绝对路径的文字。</div>
            <div class="table-wrap">
                <table>
                    <thead><tr><th style="width:22%">名称</th><th>路径</th><th style="width:100px">权限</th><th style="width:130px">操作</th></tr></thead>
                    <tbody id="roots"></tbody>
                </table>
            </div>
        </div>

        <div class="panel">
            <div id="review-block" hidden>
                <h2>待审批下载</h2>
                <div id="download-reviews"></div>
            </div>
            <h2>客户端授权</h2>
            <div class="table-wrap">
                <table>
                    <thead><tr><th>客户端</th><th style="width:105px">总权限</th><th style="width:90px">目录</th><th style="width:70px">状态</th><th style="width:190px">操作</th></tr></thead>
                    <tbody id="clients"></tbody>
                </table>
            </div>
            <div id="client-root-editor" class="client-root-editor" hidden>
                <h2 id="client-root-title">目录授权</h2>
                <div class="row">
                    <input id="client-account" maxlength="64" placeholder="本地账号（空为独立设备）">
                    <select id="client-role" aria-label="账号角色">
                        <option value="custom">按设备授权</option><option value="reader">只读</option>
                        <option value="restricted">受限：仅列表、下载需审批</option>
                    </select>
                </div>
                <div class="row" id="client-actions"></div>
                <div class="row">
                    <label><input id="client-all-roots" type="checkbox">允许访问全部共享目录</label>
                </div>
                <div class="table-wrap">
                    <table>
                        <thead><tr><th style="width:46px">允许</th><th>共享目录</th><th style="width:100px">目录上限</th><th style="width:120px">客户端权限</th></tr></thead>
                        <tbody id="client-root-access"></tbody>
                    </table>
                </div>
                <div class="row" style="margin-top:8px;margin-bottom:0">
                    <button id="save-client-roots" class="primary">保存目录授权</button>
                    <button id="cancel-client-roots">取消</button>
                </div>
            </div>
        </div>
    </section>

    <section class="panel" data-view="files" id="file-workspace">
        <div class="row file-header">
            <h2>文件管理</h2>
            <select id="root-select" aria-label="当前共享目录"></select>
            <button data-jump="access">管理共享</button>
            <span id="current-path" class="muted">/</span>
            <span id="selection-count" class="muted">已选 0 项</span>
            <select id="file-sort" aria-label="排序字段">
                <option value="name">按名称</option>
                <option value="type">按类型</option>
                <option value="size">按大小</option>
                <option value="modified">按修改时间</option>
            </select>
            <select id="file-direction" aria-label="排序方向">
                <option value="asc">升序</option>
                <option value="desc">降序</option>
            </select>
            <select id="file-page-size" aria-label="每页数量">
                <option value="20">每页 20</option>
                <option value="50">每页 50</option>
                <option value="100">每页 100</option>
            </select>
        </div>
        <div class="row">
            <button id="parent">上一级</button>
            <button id="refresh">刷新</button>
            <button id="add-files" class="primary">添加文件</button>
            <button id="add-folder">添加文件夹内容</button>
            <button id="zip" disabled>下载所选</button>
            <button id="temp-share" disabled>生成临时分享二维码</button>
            <button id="delete" class="danger" disabled>删除所选</button>
        </div>
        <details id="share-options">
            <summary>临时分享选项</summary>
            <div class="row">
            <input id="temp-share-name" aria-label="本次取件名称" maxlength="80" placeholder="本次取件名称（可选）">
            <input id="temp-share-ttl" type="number" min="1" max="1440" placeholder="有效期分钟，默认10">
            <input id="temp-share-max-downloads" type="number" min="1" max="1000" placeholder="最大下载次数">
            </div>
        </details>
        <input id="file-input" type="file" multiple hidden>
        <input id="folder-input" type="file" webkitdirectory multiple hidden>
        <div class="row" aria-live="polite">
            <span id="file-results" style="white-space:pre-line;overflow-wrap:anywhere;max-height:9rem;overflow:auto"></span>
            <button id="retry-files" hidden>重试失败项</button>
        </div>
        <div id="file-drop" class="drop-zone">拖拽文件到这里，可添加到当前共享文件夹。</div>
        <div class="table-wrap">
            <table>
                <thead><tr><th style="width:46px"><input id="select-all" type="checkbox"></th><th class="sortable" data-sort="name">名称</th><th class="sortable" data-sort="type" style="width:90px">类型</th><th class="sortable" data-sort="size" style="width:110px">大小</th><th class="sortable" data-sort="modified" style="width:170px">修改时间</th></tr></thead>
                <tbody id="files"><tr><td colspan="5" class="muted">请选择共享路径</td></tr></tbody>
            </table>
        </div>
        <div class="pager">
            <button id="file-prev">上一页</button>
            <span id="file-page-info">第 1 / 1 页</span>
            <button id="file-next">下一页</button>
        </div>
    </section>

    <section class="panel" data-view="pair" hidden>
            <h2>设备配对二维码</h2>
            <div class="two-col pairing-layout">
                <div class="pair-qr-panel">
                    <button id="make-pair" class="primary">生成配对二维码</button>
                    <p class="muted">二维码有效期 2 分钟。客户端扫码后，下面会出现待确认请求。</p>
                    <img id="pair-qr" class="qr pair-qr" alt="配对二维码" hidden>
                    <div class="qr-action-row">
                        <button id="open-pair-qr" hidden>放大查看</button>
                    </div>
                    <p id="pair-code" class="muted"></p>
                </div>
                <div class="table-wrap pair-requests-wrap">
                    <table>
                        <thead><tr><th>客户端</th><th style="width:90px">状态</th><th style="width:180px">操作</th></tr></thead>
                        <tbody id="pair-requests"></tbody>
                    </table>
                </div>
            </div>
    </section>

    <section class="panel" data-view="shares" hidden>
            <div class="row"><h2 style="margin:0">临时分享</h2><button data-jump="files">返回文件管理</button></div>
            <div id="share-result"></div>
            <div class="filters compact-filters">
                <input id="share-client-filter" placeholder="客户端/创建者">
                <input id="share-from-filter" type="datetime-local" title="开始时间">
                <input id="share-to-filter" type="datetime-local" title="结束时间">
                <input id="share-id-filter" placeholder="编号/名称">
                <input id="share-path-filter" placeholder="路径">
                <button id="share-search">查询</button>
            </div>
            <div class="table-wrap compact-table share-table-wrap">
                <table>
                    <thead><tr><th>名称</th><th style="width:130px">过期</th><th style="width:90px">下载</th><th style="width:120px">创建者</th><th style="width:120px">操作</th></tr></thead>
                    <tbody id="temp-shares"></tbody>
                </table>
            </div>
            <div class="pager">
                <button id="share-prev">上一页</button>
                <span id="share-page-info">第 1 / 1 页</span>
                <button id="share-next">下一页</button>
            </div>
    </section>

    <section class="panel" data-view="files">
        <div class="row"><h2 style="margin:0">共享目录磁盘容量</h2>
            <span id="storage-time" class="muted"></span>
            <button id="storage-refresh" style="margin-left:auto">刷新</button>
        </div>
        <div id="storage-list" class="muted"></div>
    </section>


    <section class="panel" data-view="activity" hidden>
        <h2>传输任务</h2>
        <div id="transfer-tools">
            <select id="transfer-kind" aria-label="传输方向"><option value="">全部方向</option><option value="upload">上传</option><option value="download">下载</option></select>
            <select id="transfer-status" aria-label="传输状态"><option value="">全部状态</option><option value="active">进行中</option><option value="waiting">等待续传</option><option value="verifying">校验中</option><option value="done">已完成</option><option value="failed">失败</option><option value="cancelled">已中断</option></select>
            <input id="transfer-filter" type="search" placeholder="任务编号、文件名或客户端" aria-label="搜索传输任务">
            <button id="transfer-refresh">刷新</button>
            <span id="transfer-stats"></span>
        </div>
        <div class="table-wrap">
            <table id="transfer-table">
                <thead><tr><th>文件 / 方向</th><th style="width:17%">客户端</th><th style="width:29%">进度</th><th style="width:112px">状态</th><th style="width:174px">最近更新</th></tr></thead>
                <tbody id="transfers"></tbody>
            </table>
        </div>
        <div class="pager">
            <button id="transfer-prev">上一页</button>
            <span id="transfer-page"></span>
            <button id="transfer-next">下一页</button>
        </div>
    </section>

    <section class="panel" data-view="activity" hidden>
        <h2>访问日志</h2>
        <div class="filters">
            <input id="log-client-filter" placeholder="客户端/IP">
            <input id="log-from-filter" type="datetime-local" title="开始时间">
            <input id="log-to-filter" type="datetime-local" title="结束时间">
            <input id="log-id-filter" placeholder="编号/目标">
            <input id="log-path-filter" placeholder="路径">
            <button id="log-search">查询</button>
        </div>
        <div class="table-wrap">
            <table>
                <thead><tr><th style="width:170px">时间</th><th style="width:130px">来源</th><th style="width:120px">动作</th><th>目标</th><th style="width:100px">编号</th><th style="width:80px">结果</th></tr></thead>
                <tbody id="logs"></tbody>
            </table>
        </div>
        <div class="pager">
            <button id="log-prev">上一页</button>
            <span id="log-page-info">第 1 / 1 页</span>
            <button id="log-next">下一页</button>
        </div>
    </section>
</main>

<div id="preview-modal" class="modal-backdrop" hidden>
    <div class="modal" role="dialog" aria-modal="true" aria-labelledby="preview-title">
        <div class="modal-header">
            <h2 id="preview-title">预览</h2>
            <button id="preview-close">关闭</button>
        </div>
        <div id="preview-body" class="modal-body"></div>
    </div>
</div>

<script>
const hashParams = new URLSearchParams(location.hash.replace(/^#/, ''));
const tokenFromUrl = hashParams.get('token');
if (tokenFromUrl) {
    sessionStorage.setItem('lan-admin-token', tokenFromUrl);
    history.replaceState(null, '', location.pathname);
}
const legacyAdminToken = localStorage.getItem('lan-admin-token') || '';
if (legacyAdminToken && !sessionStorage.getItem('lan-admin-token')) sessionStorage.setItem('lan-admin-token', legacyAdminToken);
localStorage.removeItem('lan-admin-token');
const state = {
    token: tokenFromUrl || sessionStorage.getItem('lan-admin-token') || '',
    config: null,
    path: '/',
    files: [],
    selected: new Set(),
    filePage: 1,
    filePageSize: 20,
    fileTotalPages: 1,
    fileSort: 'name',
    fileDirection: 'asc',
    sharePage: 1,
    shareTotalPages: 1,
    logPage: 1,
    logTotalPages: 1,
    editingClientId: '',
    pendingRootPickerSignature: '',
    previewObjectUrl: ''
};
const $ = id => document.getElementById(id);
const savedTheme = localStorage.getItem('lan-theme-mode') || 'auto';
document.documentElement.dataset.theme = savedTheme;
$('theme-mode').value = savedTheme;
$('token').value = state.token;

let currentView = 'files';
function showView(name, refresh = true) {
    if (name !== currentView && $('status').classList.contains('ok')) status('');
    currentView = name;
    for (const button of document.querySelectorAll('[data-tab]')) {
        if (button.dataset.tab === name) button.setAttribute('aria-current', 'page');
        else button.removeAttribute('aria-current');
    }
    for (const section of document.querySelectorAll('main > [data-view]')) {
        section.hidden = section.dataset.view !== name;
    }
    window.scrollTo(0, 0);
    if (!refresh || !state.token) return;
    const load = { shares: loadTempShares, pair: loadPairRequests, access: loadReviews,
        files: loadStorage, activity: () => Promise.all([loadTransfers(), loadLogs()]), settings: refreshUpdateNotice }[name];
    if (load) load().catch(e => status(e.message, false));
}
for (const button of document.querySelectorAll('[data-tab], [data-jump]')) {
    button.onclick = () => showView(button.dataset.tab || button.dataset.jump);
}

let updateBusy = false;
function updateControls() {
    const current = state.config?.updates;
    const changed = current && ($('update-channel').value.trim() !== current.channel || $('update-enabled').checked !== current.enabled);
    $('save-updates').disabled = !current || !changed || updateBusy;
    $('check-updates').disabled = !current || changed || updateBusy;
    $('skip-update').disabled = !current || changed || updateBusy;
    $('update-channel').disabled = $('update-enabled').disabled = updateBusy;
    return changed;
}
function displayUpdates(value, reset = false) {
    if (!value) return;
    state.config.updates = value;
    if (reset) {
        $('update-channel').value = value.channel;
        $('update-enabled').checked = value.enabled;
    }
    $('server-version').textContent = 'v' + value.current;
    $('update-badge').textContent = value.available ? '新' : '';
    $('release').hidden = !value.available;
    $('release-page').removeAttribute('href');
    if (value.available) {
        const page = new URL(value.page);
        if (page.protocol === 'https:') {
            $('release-page').href = page.href;
            $('release-page').textContent = '查看 ' + value.latest + ' 发布页 · ' + page.hostname;
        }
    }
    const message = value.failed ? '更新源暂不可用' : value.available ? '发现新版本' :
        !value.lastCheck ? '尚未检查' : value.latest && value.skipped === value.latest ? '已跳过 ' + value.skipped : '暂无新版本';
    $('update-state').textContent = message + (value.lastCheck ? ' · ' + fmtTime(value.lastCheck) : '') +
        (value.channel ? ' · 自定义渠道' : ' · 官方 GitHub');
    updateControls();
}
async function refreshUpdateNotice() {
    if (updateBusy || updateControls() || !state.config) return;
    const value = await api('/api/admin/updates', { headers: headers(), cache: 'no-store' });
    if (!updateBusy && !updateControls()) displayUpdates(value, true);
}
async function updateAction(action) {
    if (updateBusy || !state.config) return;
    updateBusy = true;
    updateControls();
    const choice = { enabled: $('update-enabled').checked, channel: $('update-channel').value.trim() };
    if (action === 'skip') choice.skip = state.config.updates.latest;
    try {
        if (action !== 'check') {
            const updated = await api('/api/admin/updates', { method: 'POST', headers: headers(true), body: JSON.stringify(choice) });
            displayUpdates(updated, true);
            status(action === 'skip' ? '已跳过此版。' : '更新设置已保存。');
            if (action === 'skip' || !updated.enabled) return;
        }
        $('update-state').textContent = '正在检查版本…';
        const result = await api('/api/admin/updates/check?manual=' + (action === 'check'), { method: 'POST', headers: headers() });
        displayUpdates(result, true);
    } catch (e) {
        $('update-state').textContent = e.message || '无法获取版本信息';
    } finally {
        updateBusy = false;
        updateControls();
    }
}
$('update-enabled').onchange = updateControls;
$('update-channel').oninput = updateControls;
$('save-updates').onclick = () => updateAction('save');
$('check-updates').onclick = () => updateAction('check');
$('skip-update').onclick = () => updateAction('skip');
setInterval(() => {
    if (state.token && !document.hidden) refreshUpdateNotice().catch(() => {});
}, 1800000);

const rightNames = { requireApproval:'下载审批', protectScreen:'屏幕保护与水印', preview:'预览', download:'下载', upload:'上传新文件', createFolder:'创建目录', delete:'删除', renameFile:'文件改名', renameFolder:'目录改名', overwrite:'覆盖原件' };
function confirmWrite(scope, rights) {
    const actions = Object.keys(rightNames).filter(k => !['preview','download'].includes(k) && (!rights || rights[k]));
    return !actions.length || confirm('高风险：授予读写权限\n' + scope + '\n在授权目录内，允许的操作可能包括：' +
        actions.map(k => rightNames[k]).join('、') + '。\n仍受设备和目录权限限制。操作可能导致原件丢失，确定授权？');
}

function normalizeRootPermission(value) {
    return value === 'readwrite' ? 'readwrite' : 'readonly';
}

function saveRootPermissionDefault(value) {
    const permission = normalizeRootPermission(value);
    localStorage.setItem('lan-root-default-permission', permission);
    $('root-permission').value = permission;
    return permission;
}

$('root-permission').value = normalizeRootPermission(localStorage.getItem('lan-root-default-permission') || 'readonly');
$('root-permission').onchange = e => saveRootPermissionDefault(e.target.value);

$('theme-mode').onchange = e => {
    const mode = e.target.value || 'auto';
    document.documentElement.dataset.theme = mode;
    localStorage.setItem('lan-theme-mode', mode);
};

function headers(json = false) {
    const h = { Authorization: `Bearer ${state.token}` };
    if (json) h['Content-Type'] = 'application/json';
    return h;
}

function status(text, ok = true) {
    $('status').textContent = text;
    $('status').className = 'status ' + (ok ? 'ok' : 'err');
}

async function api(url, options = {}) {
    const res = await fetch(url, options);
    if (res.status === 401) throw new Error('请重新输入管理密钥。');
    if (!res.ok) throw new Error(await res.text());
    const type = res.headers.get('content-type') || '';
    return type.includes('application/json') ? await res.json() : await res.text();
}

function fmtTime(value) {
    if (!value) return '-';
    return new Date(value).toLocaleString();
}

function fmtSize(bytes) {
    if (!bytes) return '-';
    const units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
    let size = bytes, i = 0;
    while (size >= 1024 && i < units.length - 1) { size /= 1024; i++; }
    return `${size.toFixed(i ? 1 : 0)} ${units[i]}`;
}

function escapeHtml(value) {
    return String(value ?? '').replace(/[&<>"']/g, char => ({
        '&': '&amp;',
        '<': '&lt;',
        '>': '&gt;',
        '"': '&quot;',
        "'": '&#39;'
    }[char]));
}

function fileApiUrl(endpoint, file, extra = {}) {
    const params = new URLSearchParams({
        rootId: file.rootId,
        path: file.path,
        ...extra
    });
    return `${endpoint}?${params}`;
}

function isImageFile(name) {
    return /\.(png|jpe?g|gif|webp|bmp|svg)$/i.test(name || '');
}

function isTextPreviewFile(name) {
    return /\.(txt|log|md|csv|json|xml|html?|css|js|ts|cs|ps1|cmd|bat|ini|conf|config|yml|yaml)$/i.test(name || '');
}

function isPdfFile(name) {
    return /\.pdf$/i.test(name || '');
}

function clearPreviewObjectUrl() {
    if (state.previewObjectUrl) {
        URL.revokeObjectURL(state.previewObjectUrl);
        state.previewObjectUrl = '';
    }
}

function showPreview(title, content) {
    $('preview-title').textContent = title || '预览';
    $('preview-body').innerHTML = '';
    $('preview-body').appendChild(content);
    $('preview-modal').hidden = false;
}

function closePreview() {
    $('preview-modal').hidden = true;
    $('preview-body').innerHTML = '';
    clearPreviewObjectUrl();
}

async function authorizedObjectUrl(url) {
    const res = await fetch(url, { headers: headers() });
    if (!res.ok) throw new Error(await res.text());
    return URL.createObjectURL(await res.blob());
}

async function openFileInNewTab(file) {
    const popup = window.open('', '_blank');
    try {
        const objectUrl = await authorizedObjectUrl(fileApiUrl('/api/view', file));
        if (popup) {
            popup.location.href = objectUrl;
        } else {
            window.open(objectUrl, '_blank');
        }
        setTimeout(() => URL.revokeObjectURL(objectUrl), 300000);
    } catch (error) {
        if (popup) popup.close();
        throw error;
    }
}

async function previewFile(file) {
    if (file.type === 'folder') return;
    clearPreviewObjectUrl();
    status('正在加载预览...');

    if (isImageFile(file.name)) {
        state.previewObjectUrl = await authorizedObjectUrl(fileApiUrl('/api/stream', file));
        const img = document.createElement('img');
        img.src = state.previewObjectUrl;
        img.alt = file.name;
        showPreview(file.name, img);
        status('预览已打开。');
        return;
    }

    if (isPdfFile(file.name)) {
        state.previewObjectUrl = await authorizedObjectUrl(fileApiUrl('/api/stream', file));
        const frame = document.createElement('iframe');
        frame.src = state.previewObjectUrl;
        frame.title = file.name;
        showPreview(file.name, frame);
        status('预览已打开。');
        return;
    }

    if (isTextPreviewFile(file.name)) {
        const data = await api(fileApiUrl('/api/preview/text', file, { maxChars: '12000' }), { headers: headers() });
        const pre = document.createElement('pre');
        pre.textContent = data.text + (data.truncated ? '\n\n...内容较长，预览已截断。' : '');
        showPreview(file.name, pre);
        status('预览已打开。');
        return;
    }

    await openFileInNewTab(file);
    status('文件已在新标签页打开。');
}

function parentPath(path) {
    const p = (path || '/').replace(/\/$/, '');
    const i = p.lastIndexOf('/');
    return i <= 0 ? '/' : p.slice(0, i);
}

function rootId() {
    return $('root-select').value;
}

function selectedItems() {
    if (!fileReady()) return [];
    return state.files.filter(f => state.selected.has(fileKey(f))).map(f => ({
        rootId: f.rootId, path: f.path, etag: f.etag
    }));
}

const fileKey = file => file.rootId + ':' + file.path.replace(/^\//, '');
let fileRequest = 0, configRequest = 0, fileView = null, loadingFiles = false, writingFiles = false;
const fileReady = () => fileView && fileView.root === rootId() && !loadingFiles && !writingFiles;
function batchResult(text = '', retry = null) {
    $('file-results').textContent = text;
    $('retry-files').hidden = !retry;
    $('retry-files').onclick = retry;
}

async function loadConfig(options = {}) {
    const request = ++configRequest;
    const selectedRootId = options.selectedRootId || rootId();
    const first = !state.config;
    const config = await api('/api/admin/config', { headers: headers() });
    if (request !== configRequest) return;
    const resetUpdates = first || !updateControls();
    state.config = config;
    $('workspace-name').textContent = config.serverName;
    displayUpdates(config.updates, resetUpdates);
    if (first && !config.sharedRoots.length) showView('access', false);
    const picker = state.config.desktopIntegration && ['localhost', '127.0.0.1', '[::1]'].includes(location.hostname);
    $('pick-root-folder').hidden = !picker;
    $('root-drop').hidden = !picker;
    if (!state.config.windowsPaths) {
        $('root-path').placeholder = '例如 /srv/reports';
        $('pfx-path').placeholder = '/certificates/server.pfx';
    }
    $('server-name').value = state.config.serverName;
    $('default-pickup-title').value = state.config.defaultPickupTitle;
    $('temp-share-name').placeholder = '本次取件名称：' + state.config.defaultPickupTitle;
    $('device-info').textContent = `${state.config.serverId} | ${state.config.host}:${state.config.port} | 配置: ${state.config.configPath}`;
    renderNetworkSecurity();
    renderRoots(options.selectedRootId || rootId() || selectedRootId);
    if (fileView && fileView.root !== rootId()) clearView();
    renderClients();
    loadStorage();

    if (options.refreshActivity) {
        const loads = [loadReviews(), loadPairRequests(), loadTransfers()];
        if (currentView === 'activity') loads.push(loadLogs());
        if (currentView === 'shares') loads.push(loadTempShares());
        Promise.all(loads).catch(e => status(e.message || '部分管理信息未能刷新。', false));
    }
}

function lines(values) {
    return (values || []).join('\n');
}

function parseLines(value) {
    return (value || '').split(/\r?\n|,/).map(item => item.trim()).filter(Boolean);
}

function renderNetworkSecurity() {
    const s = state.config.networkSecurity || {};
    $('deployment-mode').value = s.deploymentMode || 'lan';
    $('proxy-provider').value = s.reverseProxyProvider || 'caddy';
    $('public-https-url').value = s.publicHttpsBaseUrl || '';
    $('https-mode').value = s.httpsMode || 'selfsigned';
    $('https-port').value = s.httpsPort || 5443;
    $('pfx-path').value = s.pfxPath || '';
    $('pfx-password').value = '';
    $('clear-pfx-password').checked = false;
    $('admin-access-mode').value = s.adminAccessMode || 'localonly';
    $('trusted-admin-networks').value = lines(s.trustedAdminNetworks);
    $('trusted-proxies').value = lines(s.trustedProxyAddresses || ['127.0.0.1', '::1']);
    $('allowed-hosts').value = lines(s.allowedHosts);
    $('allowed-origins').value = lines(s.allowedCorsOrigins);
    $('token-lifetime').value = s.clientTokenLifetimeDays || 180;
    $('max-upload-gib').value = ((s.maxUploadBytes || 10737418240) / 1073741824).toFixed(1);
    $('enable-http').checked = s.enableHttp !== false;
    $('enable-https').checked = s.enableHttps !== false;
    $('require-remote-https').checked = s.requireHttpsForRemote !== false;
    $('enable-rate-limit').checked = s.enableRateLimiting !== false;
    syncNetworkSecurityFields();
}

function syncNetworkSecurityFields() {
    const mode = $('deployment-mode').value;
    const proxy = mode === 'reverseproxy';
    const directCert = !proxy;
    for (const element of document.querySelectorAll('.proxy-field')) element.hidden = !proxy;
    for (const element of document.querySelectorAll('.direct-cert-field')) element.hidden = !directCert;
    const showPfx = directCert && $('https-mode').value === 'pfx';
    for (const element of document.querySelectorAll('.pfx-field')) element.hidden = !showPfx;
    if (proxy) {
        $('enable-http').checked = true;
        $('enable-http').disabled = true;
        $('admin-access-mode').value = 'localonly';
        $('admin-access-mode').disabled = true;
    } else {
        $('enable-http').disabled = false;
        $('admin-access-mode').disabled = false;
    }
    for (const element of document.querySelectorAll('.admin-network-field')) element.hidden = $('admin-access-mode').value !== 'trustednetworks';
    if (mode !== 'lan') {
        $('require-remote-https').checked = true;
        $('require-remote-https').disabled = true;
    } else {
        $('require-remote-https').disabled = false;
    }
}

function renderRoots(selectedRootId = '') {
    $('roots').innerHTML = '';
    $('root-select').innerHTML = '';
    for (const root of state.config.sharedRoots) {
        const tr = document.createElement('tr');
        tr.innerHTML = `<td>${escapeHtml(root.name)}</td><td>${escapeHtml(root.physicalPath)}</td><td><select class="table-select" data-root-permission><option value="readonly">只读</option><option value="readwrite">读写</option></select></td><td><div class="client-actions"><button data-save-root>保存</button><button class="danger" data-delete-root>删除</button></div></td>`;
        const permissionSelect = tr.querySelector('[data-root-permission]');
        permissionSelect.value = normalizeRootPermission(root.permission);
        tr.querySelector('[data-save-root]').onclick = () => saveRootPermission(root.id, permissionSelect.value);
        tr.querySelector('[data-delete-root]').onclick = () => deleteRoot(root.id);
        $('roots').appendChild(tr);
        const opt = document.createElement('option');
        opt.value = root.id;
        opt.textContent = `${root.name} · ${root.permission === 'readwrite' ? '读写' : '只读'}`;
        if (root.id === selectedRootId) opt.selected = true;
        $('root-select').appendChild(opt);
    }
    if (state.config.sharedRoots.length === 0) $('roots').innerHTML = '<tr><td colspan="4" class="muted">还没有共享路径，请先添加一个或多个文件路径。</td></tr>';
}

function clearView() {
    fileRequest++;
    fileView = null;
    loadingFiles = false;
    Object.assign(state, { path: '/', filePage: 1, fileTotalPages: 1, files: [] });
    state.selected.clear();
    batchResult();
    renderFiles({ page: 1, totalPages: 1, total: 0 });
}

async function refreshFileManager(path = '/') {
    state.filePage = 1;
    if (rootId()) await loadFiles(path);
    else clearView();
}

function renderClients() {
    $('clients').innerHTML = '';
    for (const c of state.config.clients) {
        const tr = document.createElement('tr');
        const assignedCount = (c.rootPermissions || []).length;
        const scopeText = c.restrictToAssignedRoots ? `${assignedCount} 个` : '全部';
        tr.innerHTML = `<td>${escapeHtml(c.clientName)}<br>${escapeHtml(c.account || '')} · ${escapeHtml(({custom:'按设备',reader:'只读',restricted:'受限'})[c.role] || '按设备')}<br><span class="muted">${escapeHtml(c.clientId)}<br>凭据至 ${fmtTime(c.tokenExpiresAt)}</span></td><td><select class="table-select" data-client-permission><option value="readonly">只读</option><option value="readwrite">读写</option></select></td><td>${scopeText}</td><td>${c.enabled ? '启用' : '禁用'}</td><td><div class="client-actions"><button data-roots>目录权限</button><button data-extend>延长凭据</button><button data-id="${escapeHtml(c.clientId)}">${c.enabled ? '禁用' : '启用'}</button><button class="danger" data-del="${escapeHtml(c.clientId)}">撤销</button></div></td>`;
        const permissionSelect = tr.querySelector('[data-client-permission]');
        permissionSelect.value = c.permission === 'readwrite' || c.permission === 'admin' ? 'readwrite' : 'readonly';
        permissionSelect.onchange = async () => {
            if (permissionSelect.value === 'readwrite' && !confirmWrite(c.clientName, c.rights)) {
                permissionSelect.value = 'readonly';
                return;
            }
            try { await updateClient(c.clientId, { permission: permissionSelect.value }); }
            catch (e) { permissionSelect.value = c.permission; status(e.message, false); }
        };
        tr.querySelector('[data-roots]').onclick = () => editClientRootAccess(c.clientId);
        tr.querySelector('[data-extend]').onclick = () => updateClient(c.clientId, { extendTokenLifetime: true }).then(() => status('客户端凭据有效期已延长。')).catch(e => status(e.message, false));
        tr.querySelector('[data-id]').onclick = () => updateClient(c.clientId, { enabled: !c.enabled }).catch(e => status(e.message, false));
        tr.querySelector('[data-del]').onclick = () => revokeClient(c.clientId);
        $('clients').appendChild(tr);
    }
    if (state.config.clients.length === 0) $('clients').innerHTML = '<tr><td colspan="5" class="muted">暂无已授权客户端。</td></tr>';

    const editingClient = state.config.clients.find(client => client.clientId === state.editingClientId);
    if (editingClient) {
        renderClientRootEditor(editingClient);
    } else {
        closeClientRootEditor();
    }
}

function editClientRootAccess(clientId) {
    state.editingClientId = clientId;
    const client = state.config.clients.find(item => item.clientId === clientId);
    if (client) renderClientRootEditor(client);
}

function renderClientRootEditor(client) {
    $('client-root-editor').hidden = false;
    $('client-root-title').textContent = `目录授权：${client.clientName}`;
    $('client-account').value = client.account || '';
    $('client-role').value = client.role || 'custom';
    $('client-actions').replaceChildren();
    for (const [key, name] of Object.entries(rightNames)) {
        const label = document.createElement('label');
        const box = document.createElement('input');
        box.type = 'checkbox';
        box.dataset.right = key;
        box.checked = client.rights?.[key] === true;
        label.append(box, name);
        $('client-actions').append(label);
    }
    $('client-all-roots').checked = !client.restrictToAssignedRoots;
    $('client-root-access').innerHTML = '';
    const grants = new Map((client.rootPermissions || []).map(permission => [permission.rootId, permission.permission]));

    for (const root of state.config.sharedRoots) {
        const grant = grants.get(root.id);
        const tr = document.createElement('tr');
        tr.dataset.rootId = root.id;
        tr.innerHTML = `<td><input data-root-enabled type="checkbox"></td><td>${escapeHtml(root.name)}<br><span class="muted">${escapeHtml(root.physicalPath)}</span></td><td>${root.permission === 'readwrite' ? '读写' : '只读'}</td><td><select class="table-select" data-root-grant><option value="readonly">只读</option><option value="readwrite">读写</option></select></td>`;
        const enabled = tr.querySelector('[data-root-enabled]');
        const permission = tr.querySelector('[data-root-grant]');
        enabled.checked = !client.restrictToAssignedRoots || Boolean(grant);
        permission.value = grant === 'readwrite' || (!grant && root.permission === 'readwrite') ? 'readwrite' : 'readonly';
        enabled.onchange = syncClientRootEditor;
        $('client-root-access').appendChild(tr);
    }

    if (state.config.sharedRoots.length === 0) {
        $('client-root-access').innerHTML = '<tr><td colspan="4" class="muted">暂无共享目录。</td></tr>';
    }
    syncClientRootEditor();
}

function syncClientRootEditor() {
    const allowAll = $('client-all-roots').checked;
    for (const tr of document.querySelectorAll('#client-root-access tr[data-root-id]')) {
        const enabled = tr.querySelector('[data-root-enabled]');
        const permission = tr.querySelector('[data-root-grant]');
        enabled.disabled = allowAll;
        permission.disabled = allowAll || !enabled.checked;
    }
}

function closeClientRootEditor() {
    state.editingClientId = '';
    $('client-root-editor').hidden = true;
    $('client-root-access').innerHTML = '';
}

async function loadTempShares() {
    const params = new URLSearchParams({
        page: state.sharePage,
        pageSize: 5,
        client: $('share-client-filter').value,
        from: $('share-from-filter').value,
        to: $('share-to-filter').value,
        id: $('share-id-filter').value,
        path: $('share-path-filter').value
    });
    const result = await api(`/api/admin/temp-shares?${params}`, { headers: headers() });
    state.sharePage = result.page;
    state.shareTotalPages = result.totalPages;
    renderTempShares(result.items, result);
}

function renderTempShares(items, result) {
    $('temp-shares').innerHTML = '';
    for (const s of items || []) {
        const tr = document.createElement('tr');
        const shareName = escapeHtml(s.name);
        const pathText = escapeHtml(s.pathText || '');
        const maxDownloads = Number(s.maxDownloads || 0);
        const downloadText = maxDownloads > 0 ? `${s.downloadCount}/${maxDownloads}` : `${s.downloadCount}`;
        const stateText = s.revoked ? '已撤销' : s.limitReached ? '次数用尽' : new Date(s.expiresAt) <= new Date() ? '已到期' : '可取件';
        tr.innerHTML = `<td><a class="share-title" href="${escapeHtml(s.url)}" target="_blank" title="${shareName}">${shareName}</a><span class="muted">${stateText}</span><span class="muted share-path" title="${pathText}">${pathText}</span></td><td>${fmtTime(s.expiresAt)}</td><td>${downloadText}</td><td>${escapeHtml(s.creatorName || s.creatorId || '-')}</td><td><button class="danger" data-id="${escapeHtml(s.id)}">撤销</button></td>`;
        tr.querySelector('button').onclick = () => revokeTempShare(s.id);
        const title = tr.querySelector('.share-title');
        const badge = title.nextElementSibling;
        badge.classList.add('pickup-state');
        badge.title = s.id;
        if (stateText === '可取件') badge.classList.add('available');
        else {
            title.removeAttribute('href');
            tr.querySelector('button').disabled = true;
        }
        $('temp-shares').appendChild(tr);
    }
    if (!items?.length) $('temp-shares').innerHTML = '<tr><td colspan="5" class="muted">暂无临时分享。</td></tr>';
    $('share-page-info').textContent = `第 ${result.page} / ${result.totalPages} 页，共 ${result.total} 条`;
    $('share-prev').disabled = result.page <= 1;
    $('share-next').disabled = result.page >= result.totalPages;
}

let transferPage = 1, transferBusy = false, transfers = [];
function renderTransfers() {
    const kind = $('transfer-kind').value, status = $('transfer-status').value;
    const query = $('transfer-filter').value.trim().toLowerCase();
    const active = t => ['active', 'receiving', 'verifying'].includes(t.status);
    const direction = t => t.kind === 'download' ? 'download' : 'upload';
    const filtered = transfers.filter(t => (!kind || direction(t) === kind)
        && (!status || (status === 'active' ? active(t) : status === t.status))
        && (!query || [t.id, t.name, t.actor].join(' ').toLowerCase().includes(query)));
    const pages = Math.max(1, Math.ceil(filtered.length / 6));
    transferPage = Math.min(pages, Math.max(transferPage, 1));
    $('transfer-prev').disabled = transferPage === 1;
    $('transfer-next').disabled = transferPage === pages;
    $('transfer-page').textContent = `第 ${transferPage} / ${pages} 页，共 ${filtered.length} 项`;
    const size = n => n ? fmtSize(n) : '0 B';
    const live = transfers.filter(active);
    $('transfer-count').textContent = live.length || '';
    const rate = kind => size(live.reduce((sum, t) => sum + (direction(t) === kind ? t.speed : 0), 0)) + '/s';
    $('transfer-stats').textContent = `进行中 ${live.length} · 等待续传 ${transfers.filter(t => t.status === 'waiting').length} · 上传 ${rate('upload')} · 下载 ${rate('download')}`;
    const labels = { active:'传输中', receiving:'接收分块', waiting:'等待续传', verifying:'校验中', done:'已完成', failed:'失败', cancelled:'已中断', 'client-done':'手机确认完成', 'client-failed':'手机报告失败', 'client-retry':'手机等待重试' };
    const expanded = new Set(Array.from($('transfers').querySelectorAll('details[open]'), e => e.dataset.task));
    $('transfers').innerHTML = filtered.slice((transferPage - 1) * 6, transferPage * 6).map(t => {
        const percent = t.status === 'done' ? 100 : t.total ? Math.min(100, Math.floor(100 * t.bytes / t.total)) : null;
        const detail = size(t.bytes) + (t.total == null ? '' : ' / ' + size(t.total));
        const speed = active(t) && t.speed > 0 ? ' · ' + size(t.speed) + '/s' : '';
        const confirmed = t.status === 'receiving' && t.confirmed != null ? `<small>已确认可续传：${size(t.confirmed)}</small>` : '';
        const progress = percent == null ? '' : ` value="${percent}"`;
        const history = (t.history || []).map(h => `<small>${fmtTime(h.at)} · ${labels[h.status] || '-'} · ${size(h.bytes)}${h.reason ? ' · ' + escapeHtml(h.reason) : ''}</small>`).join('');
        const cause = { network:'网络中断', source:'源文件不可读或已变更', storage:'手机保存失败', permission:'权限不足', certificate:'证书校验失败', integrity:'文件校验失败', server:'服务器返回错误', other:'未完成' };
        const phone = t.client ? '<small>手机报告：' + (t.client.state === 'done' ? (t.kind === 'download' ? '已保存' : '上传完成') :
            (t.client.state === 'retry' ? '等待重试' : '失败') + ' · ' + (cause[t.client.cause] || '未完成')) + '</small>' : '';
        return `<tr><td>${escapeHtml(t.name)}<small>${t.kind === 'download' ? '下载' : t.kind === 'chunk' ? '分块上传' : '上传'}</small></td>
            <td>${escapeHtml(t.actor)}<small style="overflow-wrap:anywhere;user-select:all">${escapeHtml(t.id)}</small>${phone}</td><td>${detail}${speed}<progress aria-label="传输进度" max="100"${progress}></progress>${confirmed}</td>
            <td class="${escapeHtml(t.status)}">${t.status === 'done' && t.kind === 'download' ? '已发送' : labels[t.status] || '-'}${percent == null ? '' : ' ' + percent + '%'}<small>第 ${Number(t.attempts) || 1} 次</small>${t.lastError ? '<small>最近异常：' + escapeHtml(t.lastError) + '</small>' : ''}</td><td>${fmtTime(t.updated)}${history ? `<details data-task="${escapeHtml(t.id)}"${expanded.has(t.id) ? ' open' : ''}><summary>传输历史</summary>${history}</details>` : ''}</td></tr>`;
    }).join('') || '<tr><td colspan="5" class="muted">暂无匹配的传输任务。</td></tr>';
}
let storageRequest = 0;
async function loadStorage() {
    const request = ++storageRequest;
    const token = state.token;
    if (!token || document.hidden) return;
    try {
        const volumes = await api('/api/admin/storage', { headers: headers(), cache: 'no-store' });
        if (token !== state.token || request !== storageRequest) return;
        $('storage-list').innerHTML = volumes.map(v => {
            const label = escapeHtml(v.name);
            if (!v.total || v.free == null) return `<div class="storage-line"><strong>${label}</strong><span>容量不可用</span></div>`;
            const used = Math.max(0, Math.min(100, 100 - v.free * 100 / v.total));
            return `<div class="storage-line${v.low ? ' low' : ''}"><strong>${label}</strong>
                <progress aria-label="磁盘已用比例" value="${used}" max="100"></progress>
                <small>可用 ${v.free ? fmtSize(v.free) : '0 B'} / 总计 ${fmtSize(v.total)}</small>
                <span>${v.low ? '空间不足' : '已用 ' + used.toFixed(1) + '%'}</span></div>`;
        }).join('') || '暂无共享目录';
        $('storage-time').textContent = new Date().toLocaleTimeString();
    } catch {
        if (request === storageRequest) {
            $('storage-time').textContent = '';
            $('storage-list').textContent = '无法获取磁盘容量';
        }
    }
}
$('storage-refresh').onclick = loadStorage;
document.addEventListener('visibilitychange', loadStorage);
setInterval(loadStorage, 30000);

async function loadTransfers() {
    if (transferBusy || !state.token || document.hidden) return;
    transferBusy = true;
    const token = state.token;
    try {
        const data = await api('/api/admin/transfers', { headers: headers(), cache: 'no-store' });
        if (token === state.token) transfers = data;
        renderTransfers();
    } catch {
        transfers = [];
        renderTransfers();
        $('transfer-stats').textContent = '无法获取传输状态';
    } finally { transferBusy = false; }
}
for (const key of ['transfer-kind', 'transfer-status', 'transfer-filter']) {
    $(key).oninput = () => { transferPage = 1; renderTransfers(); };
}
$('transfer-prev').onclick = () => { transferPage--; renderTransfers(); };
$('transfer-next').onclick = () => { transferPage++; renderTransfers(); };
$('transfer-refresh').onclick = loadTransfers;
document.addEventListener('visibilitychange', loadTransfers);
setInterval(() => { if (currentView === 'activity') loadTransfers(); }, 3000);
setInterval(() => { if (currentView !== 'activity') loadTransfers(); }, 30000);
renderTransfers();

async function loadLogs() {
    const params = new URLSearchParams({
        page: state.logPage,
        pageSize: 20,
        client: $('log-client-filter').value,
        from: $('log-from-filter').value,
        to: $('log-to-filter').value,
        id: $('log-id-filter').value,
        path: $('log-path-filter').value
    });
    const result = await api(`/api/admin/logs/search?${params}`, { headers: headers() });
    state.logPage = result.page;
    state.logTotalPages = result.totalPages;
    renderLogs(result.items, result);
}

function renderLogs(items, result) {
    $('logs').innerHTML = '';
    for (const log of items || []) {
        const tr = document.createElement('tr');
        tr.innerHTML = `<td>${fmtTime(log.time)}</td><td>${escapeHtml(log.actorName || log.actorId || log.remoteIp)}</td><td>${escapeHtml(log.action)}</td><td>${escapeHtml(log.target)}</td><td>${escapeHtml(log.logId || '-')}</td><td>${escapeHtml(log.result)}</td>`;
        $('logs').appendChild(tr);
    }
    if (!items?.length) $('logs').innerHTML = '<tr><td colspan="6" class="muted">暂无访问日志。</td></tr>';
    $('log-page-info').textContent = `第 ${result.page} / ${result.totalPages} 页，共 ${result.total} 条`;
    $('log-prev').disabled = result.page <= 1;
    $('log-next').disabled = result.page >= result.totalPages;
}

async function loadFiles(path = state.path) {
    const request = ++fileRequest;
    const root = rootId();
    if (!root) return clearView();
    const params = new URLSearchParams({ rootId: root, path, paged: 'true', page: state.filePage,
        pageSize: state.filePageSize, sort: state.fileSort, direction: state.fileDirection });
    const current = () => request === fileRequest && root === rootId();
    loadingFiles = true;
    updateSelection();
    try {
        const fetchPage = () => api('/api/files?' + params, { headers: headers() });
        let data = await fetchPage();
        if (!current()) return;
        if (data.page > data.totalPages && data.totalPages > 0) {
            params.set('page', data.totalPages);
            data = await fetchPage();
            if (!current()) return;
        }
        if (!fileView || root !== fileView.root || path !== fileView.path) batchResult();
        state.path = path || '/';
        state.files = data.items || [];
        state.filePage = data.page || 1;
        state.fileTotalPages = data.totalPages || 1;
        fileView = { root, path: state.path, page: state.filePage, size: state.filePageSize,
            sort: state.fileSort, direction: state.fileDirection };
        state.selected.clear();
        renderFiles(data);
    } catch (error) {
        if (!current()) return;
        if (fileView && fileView.root === root) {
            state.path = fileView.path;
            state.filePage = fileView.page;
            $('file-page-size').value = state.filePageSize = fileView.size;
            $('file-sort').value = state.fileSort = fileView.sort;
            $('file-direction').value = state.fileDirection = fileView.direction;
        } else clearView();
        throw error;
    } finally {
        if (current()) {
            loadingFiles = false;
            updateSelection();
        }
    }
}

function renderFiles(pageResult = null) {
    $('current-path').textContent = state.path;
    $('files').innerHTML = '';
    for (const file of state.files) {
        const key = `${file.rootId}:${file.path.replace(/^\//, '')}`;
        const tr = document.createElement('tr');
        tr.dataset.key = key;
        const fileName = escapeHtml(file.name);
        const name = file.type === 'folder'
            ? `<button class="name-btn" type="button">${fileName}</button>`
            : `<button class="name-btn" type="button" title="点击预览或打开">${fileName}</button>`;
        tr.innerHTML = `<td><input type="checkbox"></td><td>${name}</td><td>${file.type === 'folder' ? '文件夹' : '文件'}</td><td>${fmtSize(file.size)}</td><td>${fmtTime(file.modifiedTime)}</td>`;
        tr.querySelector('input').setAttribute('aria-label', '选择 ' + file.name);
        tr.querySelector('input').checked = state.selected.has(key);
        tr.querySelector('input').onchange = e => { e.target.checked ? state.selected.add(key) : state.selected.delete(key); updateSelection(); };
        const nameButton = tr.querySelector('.name-btn');
        if (file.type === 'folder') {
            nameButton.onclick = () => { state.filePage = 1; loadFiles(file.path).catch(e => status(e.message, false)); };
        } else {
            nameButton.onclick = () => previewFile(file).catch(e => status(e.message, false));
        }
        $('files').appendChild(tr);
    }
    if (state.files.length === 0) $('files').innerHTML = rootId()
        ? '<tr><td colspan="5" class="muted">当前文件夹为空。</td></tr>'
        : '<tr><td colspan="5" class="muted">暂无共享目录</td></tr>';
    if (pageResult) {
        $('file-page-info').textContent = `第 ${pageResult.page} / ${pageResult.totalPages} 页，共 ${pageResult.total} 项`;
        $('file-prev').disabled = pageResult.page <= 1;
        $('file-next').disabled = pageResult.page >= pageResult.totalPages;
    }
    updateSelection();
}

function updateSelection() {
    const ready = fileReady();
    const count = state.selected.size;
    $('selection-count').textContent = loadingFiles ? '正在加载…' : '已选 ' + count + ' 项';
    $('files').inert = !ready;
    for (const id of ['root-select', 'refresh', 'parent', 'file-sort', 'file-direction', 'file-page-size']) $(id).disabled = writingFiles;
    for (const id of ['add-files', 'add-folder', 'select-all', 'retry-files']) $(id).disabled = !ready;
    for (const id of ['zip', 'delete', 'temp-share']) $(id).disabled = !ready || !count;
    $('file-prev').disabled = writingFiles || loadingFiles || state.filePage <= 1;
    $('file-next').disabled = writingFiles || loadingFiles || state.filePage >= state.fileTotalPages;
    $('select-all').checked = state.files.length > 0 && count === state.files.length;
    for (const tr of document.querySelectorAll('#files tr[data-key]')) tr.classList.toggle('selected', state.selected.has(tr.dataset.key));
}

async function loadReviews() {
    if (!state.token) return;
    const rows = await api('/api/admin/download-requests', { headers: headers() });
    $('review-count').textContent = rows.length || '';
    $('review-block').hidden = !rows.length;
    $('download-reviews').replaceChildren();
    for (const row of rows) {
        const el = document.createElement('div');
        el.className = 'row';
        const root = state.config?.sharedRoots?.find(r => r.id === row.rootId);
        const label = document.createElement('span');
        label.textContent = row.clientName + ' (' + row.clientId + ') · ' + (root?.name || row.rootId) + ' : ' + row.path + ' · ' + fmtTime(row.expires);
        label.style.overflowWrap = 'anywhere';
        el.append(label);
        for (const allow of [true, false]) {
            const btn = document.createElement('button');
            btn.className = allow ? 'primary' : 'danger';
            btn.textContent = allow ? '批准下载' : '拒绝';
            btn.onclick = async () => {
                try {
                    await api('/api/admin/download-requests/' + encodeURIComponent(row.id) + '?allow=' + allow,
                              { method:'POST', headers:headers() });
                    await loadReviews();
                } catch (e) { status(e.message, false); }
            };
            el.append(btn);
        }
        $('download-reviews').append(el);
    }
}

async function loadPairRequests() {
    if (!state.token) return;
    const rows = await api('/api/admin/pairing/requests', { headers: headers() });
    $('pair-count').textContent = rows.filter(r => r.status === 'pending').length || '';
    $('pair-requests').innerHTML = '';
    for (const r of rows) {
        const tr = document.createElement('tr');
        const requestId = escapeHtml(r.requestId);
        tr.innerHTML = `<td>${escapeHtml(r.clientName)}<br><span class="muted">${escapeHtml(r.clientId)}</span></td><td>${escapeHtml(({pending:'待审批',approved:'已批准',denied:'已拒绝',expired:'已过期'})[r.status] || r.status)}</td><td>${r.status === 'pending' ? `<button data-r="${requestId}" data-p="readonly">只读</button> <button data-r="${requestId}" data-p="readwrite">读写</button> <button class="danger" data-d="${requestId}">拒绝</button>` : '-'}</td>`;
        for (const btn of tr.querySelectorAll('[data-r]')) btn.onclick = () => approvePair(btn.dataset.r, btn.dataset.p);
        const deny = tr.querySelector('[data-d]');
        if (deny) deny.onclick = () => denyPair(deny.dataset.d);
        $('pair-requests').appendChild(tr);
    }
    if (rows.length === 0) $('pair-requests').innerHTML = '<tr><td colspan="3" class="muted">暂无配对请求。</td></tr>';
}

function rootSignature() {
    return JSON.stringify((state.config?.sharedRoots || []).map(root => ({
        id: root.id,
        name: root.name,
        path: root.physicalPath,
        permission: root.permission
    })));
}

function delay(ms) {
    return new Promise(resolve => setTimeout(resolve, ms));
}

async function completeSharedRootRefresh(previousSignature) {
    if (!state.pendingRootPickerSignature) return;
    state.pendingRootPickerSignature = '';
    await refreshFileManager('/');
    status('共享路径已刷新。');
}

async function pollSharedRootRefresh(previousSignature) {
    state.pendingRootPickerSignature = previousSignature;
    for (let attempt = 0; attempt < 180; attempt++) {
        await delay(1000);
        await loadConfig();
        if (rootSignature() !== previousSignature) {
            await completeSharedRootRefresh(previousSignature);
            return;
        }
    }

    state.pendingRootPickerSignature = '';
    await loadConfig();
    await refreshFileManager('/');
    status('共享路径已刷新。如果刚才取消了选择，则不会新增路径。');
}

async function deleteRoot(id) {
    if (!confirm('确定删除这个共享路径配置吗？不会删除磁盘文件。')) return;
    await api(`/api/admin/roots/${encodeURIComponent(id)}`, { method: 'DELETE', headers: headers() });
    await loadConfig();
    await refreshFileManager('/');
}

async function saveRootPermission(id, permission) {
    if (permission === 'readwrite' && !confirmWrite(state.config.sharedRoots.find(r => r.id === id)?.name || id)) return;
    const updated = await api(`/api/admin/roots/${encodeURIComponent(id)}`, {
        method: 'PUT',
        headers: headers(true),
        body: JSON.stringify({ permission })
    });
    saveRootPermissionDefault(updated.permission);
    await loadConfig({ selectedRootId: id });
    await refreshFileManager(state.path);
    status('共享路径权限已更新。');
}

async function updateClient(id, body) {
    await api(`/api/admin/clients/${encodeURIComponent(id)}`, { method: 'POST', headers: headers(true), body: JSON.stringify(body) });
    await loadConfig();
}

async function saveClientRootAccess() {
    const clientId = state.editingClientId;
    if (!clientId) return;
    const restrictToAssignedRoots = !$('client-all-roots').checked;
    const rootPermissions = [];
    if (restrictToAssignedRoots) {
        for (const tr of document.querySelectorAll('#client-root-access tr[data-root-id]')) {
            if (!tr.querySelector('[data-root-enabled]').checked) continue;
            rootPermissions.push({
                rootId: tr.dataset.rootId,
                permission: tr.querySelector('[data-root-grant]').value
            });
        }
    }

    const client = state.config.clients.find(c => c.clientId === clientId);
    const rights = Object.fromEntries(Array.from($('client-actions').querySelectorAll('input'), el => [el.dataset.right, el.checked]));
    if ((client.permission !== 'readonly' || rights.delete || rights.overwrite || rights.renameFile || rights.renameFolder) &&
        !confirmWrite(client.clientName, rights)) return;
    const account = $('client-account').value.trim(), role = $('client-role').value;
    const linked = state.config.clients.filter(c => account && c.clientId !== clientId && c.account?.toLowerCase() === account.toLowerCase());
    if (linked.some(c => c.role !== role) && !confirm('同账号的所有设备将一起切换角色，可能改变读写和审批权限。继续？')) return;
    if (rights.requireApproval && rights.preview && role !== 'restricted' && !confirm('原文件预览也会传输文件内容。严格控制请关闭预览。继续？')) return;
    await updateClient(clientId, { account, role, restrictToAssignedRoots, rootPermissions, rights });
    closeClientRootEditor();
    status('客户端目录授权已保存。');
}

async function revokeClient(id) {
    if (!confirm('确定撤销这个客户端吗？旧 token 将无法访问。')) return;
    await api(`/api/admin/clients/${encodeURIComponent(id)}`, { method: 'DELETE', headers: headers() });
    await loadConfig();
}

async function revokeTempShare(id) {
    await api(`/api/admin/temp-shares/${encodeURIComponent(id)}`, { method: 'DELETE', headers: headers() });
    await loadTempShares();
}

async function approvePair(id, permission) {
    if (permission === 'readwrite' && !confirmWrite('新配对设备', {upload:true, createFolder:true})) return;
    await api(`/api/admin/pairing/requests/${encodeURIComponent(id)}/approve`, { method: 'POST', headers: headers(true), body: JSON.stringify({ permission }) });
    await loadConfig();
    await loadPairRequests();
}

async function denyPair(id) {
    await api(`/api/admin/pairing/requests/${encodeURIComponent(id)}/deny`, { method: 'POST', headers: headers() });
    await loadPairRequests();
}

async function uploadFiles(files) {
    const batch = Array.from(files || []).filter(file => file && file.size >= 0);
    if (!batch.length) return;
    if (!fileReady()) return status('请等待当前目录就绪。', false);
    const origin = fileView;
    const url = '/api/upload?' + new URLSearchParams({ rootId: origin.root, path: origin.path });
    const failed = [], details = [];
    let sent = 0;
    writingFiles = true;
    updateSelection();
    try {
        for (const [index, file] of batch.entries()) {
            if (origin !== fileView || loadingFiles) break;
            sent++;
            const name = file.webkitRelativePath || file.name;
            batchResult('正在上传 ' + (index + 1) + '/' + batch.length + '：' + name);
            const form = new FormData();
            form.append('files', file, name);
            try {
                await api(url, { method: 'POST', headers: headers(), body: form });
            } catch (error) {
                failed.push(file);
                details.push(name + '：' + error.message);
            }
        }
        if (origin !== fileView || loadingFiles) return;
        const message = '上传成功 ' + (sent - failed.length) + '，失败 ' + failed.length + '，未发送 ' + (batch.length - sent);
        batchResult([message, ...details].join('\n'), failed.length ? () => uploadFiles(failed) : null);
        await loadFiles(origin.path);
    } catch (e) { status(e.message, false); }
    finally { writingFiles = false; updateSelection(); }
}

function openRootFolderPicker() {
    if ($('pick-root-folder').hidden) return;
    if (!state.token) {
        status('请先保存管理密钥。', false);
        return;
    }

    const params = new URLSearchParams({
        token: state.token,
        name: $('root-name').value,
        permission: saveRootPermissionDefault($('root-permission').value),
        promptPermission: '1'
    });

    const previousSignature = rootSignature();
    location.href = `lanfileserver://pick-folder?${params.toString()}`;
    status('正在打开权限选择和 Windows 文件夹选择器，选择完成后会自动添加共享路径。');
    pollSharedRootRefresh(previousSignature).catch(e => status(e.message, false));
}

window.addEventListener('focus', () => {
    const previousSignature = state.pendingRootPickerSignature;
    if (!previousSignature) return;
    loadConfig()
        .then(() => {
            if (state.pendingRootPickerSignature && rootSignature() !== previousSignature) {
                return completeSharedRootRefresh(previousSignature);
            }
            return null;
        })
        .catch(e => status(e.message, false));
});

function setupDropZone(id, onDrop) {
    const zone = $(id);
    zone.ondragover = event => {
        event.preventDefault();
        zone.classList.add('dragging');
    };
    zone.ondragleave = () => zone.classList.remove('dragging');
    zone.ondrop = event => {
        event.preventDefault();
        zone.classList.remove('dragging');
        onDrop(event);
    };
}

$('save-token').onclick = async () => {
    state.token = $('token').value.trim();
    sessionStorage.setItem('lan-admin-token', state.token);
    try {
        await loadConfig({ refreshActivity: true });
        await refreshFileManager('/');
        status('管理密钥已保存。');
    } catch (e) { status(e.message, false); }
};

$('save-device').onclick = async () => {
    try {
        await api('/api/admin/device', { method: 'POST', headers: headers(true), body: JSON.stringify({ serverName: $('server-name').value, defaultPickupTitle: $('default-pickup-title').value }) });
        await loadConfig();
        status('设备设置已保存。');
    } catch (e) { status(e.message, false); }
};

$('deployment-mode').onchange = syncNetworkSecurityFields;
$('https-mode').onchange = syncNetworkSecurityFields;
$('admin-access-mode').onchange = syncNetworkSecurityFields;
$('save-network-security').onclick = async () => {
    try {
        const body = {
            deploymentMode: $('deployment-mode').value,
            reverseProxyProvider: $('proxy-provider').value,
            enableHttp: $('enable-http').checked,
            enableHttps: $('enable-https').checked,
            httpsPort: Number($('https-port').value || 5443),
            httpsMode: $('https-mode').value,
            pfxPath: $('pfx-path').value.trim(),
            publicHttpsBaseUrl: $('public-https-url').value.trim(),
            adminAccessMode: $('admin-access-mode').value,
            trustedAdminNetworks: parseLines($('trusted-admin-networks').value),
            trustedProxyAddresses: parseLines($('trusted-proxies').value),
            allowedHosts: parseLines($('allowed-hosts').value),
            allowedCorsOrigins: parseLines($('allowed-origins').value),
            requireHttpsForRemote: $('require-remote-https').checked,
            enableRateLimiting: $('enable-rate-limit').checked,
            clientTokenLifetimeDays: Number($('token-lifetime').value || 180),
            maxUploadBytes: Math.round(Number($('max-upload-gib').value || 10) * 1073741824)
        };
        if ($('clear-pfx-password').checked) body.pfxPassword = '';
        else if ($('pfx-password').value) body.pfxPassword = $('pfx-password').value;
        await api('/api/admin/network-security', { method: 'POST', headers: headers(true), body: JSON.stringify(body) });
        await loadConfig();
        status('网络与零信任配置已保存。请重新运行安装程序或重启服务使监听和防火墙设置生效。');
    } catch (e) { status(e.message, false); }
};
$('show-proxy-config').onclick = async () => {
    try {
        const result = await api('/api/admin/network-security/proxy-config', { headers: headers() });
        $('proxy-config').textContent = result.content;
        $('proxy-config').hidden = false;
    } catch (e) { status(e.message, false); }
};

$('add-root').onclick = async () => {
    if ($('root-permission').value === 'readwrite' && !confirmWrite($('root-path').value)) return;
    try {
        const root = await api('/api/admin/roots', { method: 'POST', headers: headers(true), body: JSON.stringify({ name: $('root-name').value, path: $('root-path').value, permission: $('root-permission').value }) });
        saveRootPermissionDefault(root.permission);
        $('root-name').value = ''; $('root-path').value = '';
        await loadConfig({ selectedRootId: root.id });
        await refreshFileManager('/');
        status('共享路径已添加。');
    } catch (e) { status(e.message, false); }
};

$('root-select').onchange = () => { clearView(); loadFiles('/').catch(e => status(e.message, false)); };
$('parent').onclick = () => { state.filePage = 1; loadFiles(parentPath(state.path)).catch(e => status(e.message, false)); };
$('refresh').onclick = () => loadFiles(state.path).catch(e => status(e.message, false));
$('file-sort').onchange = e => { state.fileSort = e.target.value; state.filePage = 1; loadFiles(state.path).catch(err => status(err.message, false)); };
$('file-direction').onchange = e => { state.fileDirection = e.target.value; state.filePage = 1; loadFiles(state.path).catch(err => status(err.message, false)); };
$('file-page-size').onchange = e => { state.filePageSize = Number(e.target.value) || 20; state.filePage = 1; loadFiles(state.path).catch(err => status(err.message, false)); };
$('file-prev').onclick = () => { if (state.filePage > 1) { state.filePage -= 1; loadFiles(state.path).catch(e => status(e.message, false)); } };
$('file-next').onclick = () => { if (state.filePage < state.fileTotalPages) { state.filePage += 1; loadFiles(state.path).catch(e => status(e.message, false)); } };
$('add-files').onclick = () => $('file-input').click();
$('add-folder').onclick = () => $('folder-input').click();
$('file-input').onchange = e => uploadFiles(e.target.files).finally(() => { e.target.value = ''; });
$('folder-input').onchange = e => uploadFiles(e.target.files).finally(() => { e.target.value = ''; });
$('pick-root-folder').onclick = openRootFolderPicker;
$('root-drop').onclick = openRootFolderPicker;
$('client-all-roots').onchange = syncClientRootEditor;
$('save-client-roots').onclick = () => saveClientRootAccess().catch(e => status(e.message, false));
$('cancel-client-roots').onclick = closeClientRootEditor;
for (const th of document.querySelectorAll('th.sortable')) {
    th.onclick = () => {
        if (writingFiles) return;
        const nextSort = th.dataset.sort;
        state.fileDirection = state.fileSort === nextSort && state.fileDirection === 'asc' ? 'desc' : 'asc';
        state.fileSort = nextSort;
        $('file-sort').value = state.fileSort;
        $('file-direction').value = state.fileDirection;
        state.filePage = 1;
        loadFiles(state.path).catch(e => status(e.message, false));
    };
}

setupDropZone('file-drop', event => uploadFiles(event.dataTransfer.files));
setupDropZone('root-drop', event => {
    const text = event.dataTransfer.getData('text/plain').trim();
    if (text) {
        $('root-path').value = text.replace(/^file:\/\//i, '');
        status('已填入拖入的路径文字，请确认后添加。');
        return;
    }

    status('浏览器不会暴露拖入文件夹的真实路径，已改用 Windows 文件夹选择器。');
    openRootFolderPicker();
});

$('share-search').onclick = () => { state.sharePage = 1; loadTempShares().catch(e => status(e.message, false)); };
$('share-prev').onclick = () => { if (state.sharePage > 1) { state.sharePage -= 1; loadTempShares().catch(e => status(e.message, false)); } };
$('share-next').onclick = () => { if (state.sharePage < state.shareTotalPages) { state.sharePage += 1; loadTempShares().catch(e => status(e.message, false)); } };
$('log-search').onclick = () => { state.logPage = 1; loadLogs().catch(e => status(e.message, false)); };
$('log-prev').onclick = () => { if (state.logPage > 1) { state.logPage -= 1; loadLogs().catch(e => status(e.message, false)); } };
$('log-next').onclick = () => { if (state.logPage < state.logTotalPages) { state.logPage += 1; loadLogs().catch(e => status(e.message, false)); } };

$('select-all').onchange = e => {
    if (e.target.checked) {
        for (const file of state.files) state.selected.add(`${file.rootId}:${file.path.replace(/^\//, '')}`);
    } else {
        state.selected.clear();
    }
    renderFiles();
};

$('zip').onclick = async () => {
    try {
        const res = await fetch('/api/download-zip', { method: 'POST', headers: headers(true), body: JSON.stringify({ items: selectedItems() }) });
        if (!res.ok) throw new Error(await res.text());
        const blob = await res.blob();
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url; a.download = `LanFileServer-${Date.now()}.zip`; a.click();
        URL.revokeObjectURL(url);
    } catch (e) { status(e.message, false); }
};

$('delete').onclick = async () => {
    const items = selectedItems();
    if (!items.length || !confirm('确定删除选中的 ' + items.length + ' 项吗？')) return;
    const origin = fileView;
    writingFiles = true;
    updateSelection();
    try {
        const result = await api('/api/files/delete', { method: 'POST', headers: headers(true), body: JSON.stringify({ items }) });
        if (origin !== fileView || loadingFiles) return;
        const errors = (result.results || []).filter(item => item.status !== 'ok');
        batchResult([result.message, ...errors.map(item => item.path + '：' + item.message)].join('\n'));
        const failed = new Set(errors.filter(item => item.status === 'failed').map(fileKey));
        const retry = new Map(items.filter(item => failed.has(fileKey(item))).map(item => [fileKey(item), item.etag]));
        state.selected.clear();
        const generation = fileRequest + 1;
        await loadFiles(origin.path);
        if (generation !== fileRequest) return;
        for (const file of state.files) {
            if (file.etag && retry.get(fileKey(file)) === file.etag) state.selected.add(fileKey(file));
        }
        renderFiles();
    } catch (e) {
        if (origin === fileView) {
            state.selected.clear();
            renderFiles();
            status(e.message, false);
        }
    } finally { writingFiles = false; updateSelection(); }
};

$('temp-share').onclick = async () => {
    try {
        const items = selectedItems();
        const body = {
            name: $('temp-share-name').value.trim(),
            ttlMinutes: Number($('temp-share-ttl').value) || 10,
            items
        };
        const maxDownloads = Number($('temp-share-max-downloads').value);
        if (Number.isFinite(maxDownloads) && maxDownloads > 0) {
            body.maxDownloads = maxDownloads;
        }
        const result = await api('/api/admin/temp-shares', { method: 'POST', headers: headers(true), body: JSON.stringify(body) });
        $('temp-share-name').value = '';
        $('share-result').innerHTML = `<p><a href="${escapeHtml(result.url)}" target="_blank">${escapeHtml(result.url)}</a></p><img class="qr" src="${escapeHtml(result.qrDataUrl)}" alt="临时分享二维码">`;
        state.sharePage = 1;
        showView('shares', false);
        await loadTempShares();
        status('临时分享二维码已生成。');
    } catch (e) { status(e.message, false); }
};

function openPairQrPreview() {
    const src = $('pair-qr').src;
    if (!src) return;
    clearPreviewObjectUrl();
    const img = document.createElement('img');
    img.src = src;
    img.alt = '配对二维码';
    showPreview('配对二维码', img);
}

$('preview-close').onclick = closePreview;
$('preview-modal').onclick = e => { if (e.target === $('preview-modal')) closePreview(); };
document.addEventListener('keydown', e => { if (e.key === 'Escape' && !$('preview-modal').hidden) closePreview(); });
$('open-pair-qr').onclick = openPairQrPreview;
$('pair-qr').onclick = openPairQrPreview;

$('make-pair').onclick = async () => {
    try {
        const r = await api('/api/admin/pairing/start', { method: 'POST', headers: headers() });
        $('pair-qr').src = r.qrDataUrl;
        $('pair-qr').hidden = false;
        $('open-pair-qr').hidden = false;
        const label = r.manualCode ? '手动配对码（App 3.1+）' : '配对码';
        const addresses = r.manualCode ? [r.payload.host, ...r.payload.pairingHosts].map(host => host + ':' + r.payload.https.port).join('  /  ') : '';
        $('pair-code').textContent = `${label}：${r.manualCode || r.pairCode}，有效至 ${fmtTime(r.expiresAt)}  ${addresses}`;
        status('配对二维码已生成。');
    } catch (e) { status(e.message, false); }
};

setInterval(() => { if (!document.hidden) loadReviews().catch(() => {}); }, 5000);
setInterval(() => { if (!document.hidden) loadPairRequests().catch(() => {}); }, 10000);
if (state.token) loadConfig({ refreshActivity: true }).then(() => refreshFileManager('/')).catch(e => status(e.message || '请重新输入管理密钥。', false));
else status('请输入管理密钥以连接服务器。');
</script>
</body>
</html>
""";
    }
}
