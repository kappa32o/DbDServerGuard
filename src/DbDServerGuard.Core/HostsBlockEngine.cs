using System.Text;

namespace DbDServerGuard.Core;

/// <summary>
/// hostsファイル内の本ツール管理ブロックの解析結果。
/// </summary>
public sealed class HostsBlockState
{
    /// <summary>0.0.0.0 に向けられているホスト名（小文字）。</summary>
    public SortedSet<string> BlockedHosts { get; } = new(StringComparer.Ordinal);

    /// <summary>0.0.0.0 以外の実IPへリダイレクトされている行が含まれるか。</summary>
    public bool HasRedirectedEntries { get; set; }

    /// <summary>
    /// 全ホスト名がブロックされていない（＝許可状態の）リージョンコード一覧を返す。
    /// </summary>
    public SortedSet<string> GetAllowedRegions(RegionCatalog catalog)
    {
        var allowed = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var region in catalog.Regions)
        {
            var isAllowed = region.Hosts.All(h => !BlockedHosts.Contains(h.ToLowerInvariant()));
            if (isAllowed)
            {
                allowed.Add(region.Code);
            }
        }
        return allowed;
    }
}

/// <summary>
/// hostsファイルの管理ブロック生成・読込・差し替え・競合退避を行う純粋ロジック。
/// </summary>
public static class HostsBlockEngine
{
    /// <summary>ブロックの開始・終了マーカー行。</summary>
    public const string Marker = "# --+ DbDServerGuard +--";

    /// <summary>管理ブロック外にある競合エントリを一時退避するときに付ける接頭辞。</summary>
    public const string DisabledTag = "#[dsg-disabled] ";

    /// <summary>
    /// 許可リージョン集合から、マーカー内へ書き込む本文（LF改行）を生成する。
    /// </summary>
    public static string RenderBlock(ISet<string> allowedRegions, RegionCatalog catalog)
    {
        var sb = new StringBuilder();
        sb.Append("# Added by DbDServerGuard. このマーカー間は自動管理されます。\n");
        sb.Append("# 許可リージョンはコメントアウト、その他は 0.0.0.0 でブロックされます。\n\n");

        foreach (var region in catalog.Regions)
        {
            var isAllowed = allowedRegions.Contains(region.Code);
            foreach (var host in region.Hosts)
            {
                if (!RegionCatalog.IsValidAllowedHost(host))
                {
                    throw new InvalidDataException(L.F("許可されていないホスト名が含まれているため hosts 生成を中止しました: {0}", host));
                }
                sb.Append(isAllowed ? "#        " : "0.0.0.0  ");
                sb.Append(host);
                sb.Append('\n');
            }
        }

        sb.Append('\n');
        foreach (var region in catalog.AlwaysBlocked)
        {
            foreach (var host in region.Hosts)
            {
                if (!RegionCatalog.IsValidAllowedHost(host))
                {
                    throw new InvalidDataException(L.F("許可されていないホスト名が含まれているため hosts 生成を中止しました: {0}", host));
                }
                sb.Append("0.0.0.0  ");
                sb.Append(host);
                sb.Append('\n');
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// hostsファイル全文から管理ブロックを読み取る。存在しない場合は null。
    /// </summary>
    public static HostsBlockState? ReadBlock(string text)
    {
        var lf = ToLf(text);
        var span = FindBlock(lf);
        if (span is null)
        {
            return null;
        }

        var inner = lf.Substring(span.Value.InnerStart, span.Value.InnerEnd - span.Value.InnerStart);
        var state = new HostsBlockState();

        foreach (var rawLine in inner.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            var addr = parts[0];
            var names = parts.Skip(1).TakeWhile(p => !p.StartsWith('#')).ToList();
            if (names.Count == 0)
            {
                continue;
            }

            if (addr == "0.0.0.0")
            {
                foreach (var n in names)
                {
                    state.BlockedHosts.Add(n.ToLowerInvariant());
                }
            }
            else
            {
                state.HasRedirectedEntries = true;
            }
        }

        return state;
    }

    /// <summary>
    /// 元のhostsファイルに対して管理ブロックを適用（block != null）または除去（block == null）した結果を返す。
    /// 元の改行コードを維持し、管理ブロック外の競合行は適用時に退避・解除時に復元する。
    /// </summary>
    public static string WriteBlock(
        string original,
        string? blockInner,
        HashSet<string> managedHosts,
        string defaultNewLine = "\r\n")
    {
        var newline = original.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : original.Contains('\n', StringComparison.Ordinal)
                ? "\n"
                : defaultNewLine;

        var lf = ToLf(original);
        EnsureMarkersArePaired(lf);

        // 既存ブロック（および直前に追加した空行）を取り除く
        string rest;
        var span = FindBlock(lf);
        if (span is not null)
        {
            var before = lf[..span.Value.Start];
            if (before.EndsWith("\n\n", StringComparison.Ordinal))
            {
                before = before[..^1];
            }

            var after = lf[span.Value.End..];
            if (after.StartsWith('\n'))
            {
                after = after[1..];
            }

            rest = before + after;
        }
        else
        {
            rest = lf;
        }

        // 管理ブロック外の競合行を、有効化時は一時コメントアウト、無効化時は元へ復元する
        var hadTrailingNewLine = rest.EndsWith('\n');
        var lines = rest.Split('\n').ToList();
        if (hadTrailingNewLine && lines.Count > 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        for (var i = 0; i < lines.Count; i++)
        {
            if (blockInner is not null)
            {
                if (MapsManagedHost(lines[i], managedHosts))
                {
                    lines[i] = DisabledTag + lines[i];
                }
            }
            else if (lines[i].StartsWith(DisabledTag, StringComparison.Ordinal))
            {
                lines[i] = lines[i][DisabledTag.Length..];
            }
        }

        var sb = new StringBuilder();
        sb.Append(string.Join("\n", lines));
        if (hadTrailingNewLine)
        {
            sb.Append('\n');
        }

        if (blockInner is not null)
        {
            if (sb.Length > 0 && sb[^1] != '\n')
            {
                sb.Append('\n');
            }
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(Marker);
            sb.Append('\n');
            sb.Append(ToLf(blockInner));
            if (sb.Length > 0 && sb[^1] != '\n')
            {
                sb.Append('\n');
            }
            sb.Append(Marker);
            sb.Append('\n');
        }

        var resultLf = sb.ToString();
        return newline == "\n" ? resultLf : resultLf.Replace("\n", newline, StringComparison.Ordinal);
    }

    /// <summary>
    /// 管理ブロック外で本ツールの対象ホスト名を指定している競合行を一覧で返す。
    /// </summary>
    public static List<string> FindConflicts(string text, HashSet<string> managedHosts)
    {
        var lf = ToLf(text);
        var span = FindBlock(lf);
        var outside = span is not null
            ? lf[..span.Value.Start] + lf[span.Value.End..]
            : lf;

        var conflicts = new List<string>();
        foreach (var line in outside.Split('\n'))
        {
            if (MapsManagedHost(line, managedHosts))
            {
                conflicts.Add(line.Trim());
            }
        }
        return conflicts;
    }

    /// <summary>
    /// Windows標準の初期hostsファイル内容を返す。
    /// </summary>
    public static string DefaultWindowsHosts()
    {
        return string.Join("\r\n", new[]
        {
            "# Copyright (c) 1993-2009 Microsoft Corp.",
            "#",
            "# This is a sample HOSTS file used by Microsoft TCP/IP for Windows.",
            "#",
            "# localhost name resolution is handled within DNS itself.",
            "#\t127.0.0.1       localhost",
            "#\t::1             localhost",
            "",
        });
    }

    private static string ToLf(string s) => s.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);

    /// <summary>
    /// マーカーが「なし」か「開始・終了の1組」でなければ中断する。
    /// 範囲を推測して書き換えると、無関係な行まで削除するおそれがあるため。
    /// </summary>
    private static void EnsureMarkersArePaired(string lf)
    {
        var count = 0;
        var from = 0;
        while (FindMarkerLine(lf, from) is int pos)
        {
            count++;
            from = pos + Marker.Length;
        }

        if (count is not (0 or 2))
        {
            throw new InvalidDataException(
                L.F("hosts の管理マーカーが {0} 個あり、管理範囲を特定できないため変更を中止しました。hosts を開いて「{1}」の行と、その間の不要な行を手動で整理してください。", count, Marker));
        }
    }

    private readonly record struct BlockSpan(int Start, int InnerStart, int InnerEnd, int End);

    private static BlockSpan? FindBlock(string lf)
    {
        var start = FindMarkerLine(lf, 0);
        if (start is null)
        {
            return null;
        }

        var innerStart = start.Value + Marker.Length;
        var second = FindMarkerLine(lf, innerStart);
        return second is not null
            ? new BlockSpan(start.Value, innerStart, second.Value, second.Value + Marker.Length)
            : new BlockSpan(start.Value, innerStart, lf.Length, lf.Length);
    }

    private static int? FindMarkerLine(string lf, int from)
    {
        var search = from;
        while (search <= lf.Length)
        {
            var pos = lf.IndexOf(Marker, search, StringComparison.Ordinal);
            if (pos < 0)
            {
                return null;
            }

            var lineStart = lf.LastIndexOf('\n', Math.Max(0, pos - 1));
            lineStart = lineStart < 0 ? 0 : lineStart + 1;
            var lineEnd = lf.IndexOf('\n', pos);
            if (lineEnd < 0)
            {
                lineEnd = lf.Length;
            }

            if (lf.Substring(lineStart, lineEnd - lineStart).Trim() == Marker)
            {
                return pos;
            }

            search = pos + Marker.Length;
        }
        return null;
    }

    private static bool MapsManagedHost(string line, HashSet<string> managedHosts)
    {
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
        {
            return false;
        }

        var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return false;
        }

        return parts.Skip(1)
            .TakeWhile(p => !p.StartsWith('#'))
            .Any(h => managedHosts.Contains(h.ToLowerInvariant()));
    }
}
