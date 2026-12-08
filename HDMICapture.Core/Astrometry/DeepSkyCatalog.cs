using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace HDMICapture.Core.Astrometry;

public enum SkyObjectKind
{
    Messier,
    NgcIc,
    Nebula,       // Sh2・vdB・LDN・Barnard など
    Planetary,    // PK
    Galaxy,       // PGC・LEDA・UGC など
    Star,         // 固有名のある恒星
    Other,
}

/// <summary>カタログの1天体。</summary>
public sealed record SkyObject(double RaDeg, double DecDeg, IReadOnlyList<string> Names, double MajorArcmin, double MinorArcmin, double PaDeg, SkyObjectKind Kind)
{
    /// <summary>表示名（最初の名前、ほかの名前があれば括弧で）。</summary>
    public string DisplayName => Names.Count > 1 ? $"{Names[0]}（{string.Join("・", Names.Skip(1).Take(2))}）" : Names[0];
    public string ShortName => Names[0];
}

/// <summary>
/// 天体のカタログ。ASTAP に付いている deep_sky.csv（HNSKY のデータベースから抜き出した約 3 万天体）を読む。
/// </summary>
/// <remarks>
/// deep_sky.csv の元データ（SAC、Steinicke の REV NGC/IC、HyperLEDA など）は非商用なら自由に使える条件なので、
/// このアプリには同梱せず、インストール済みの ASTAP のファイルを実行時に読む。
/// 形式：1 行目は説明、2 行目は列の説明、3 行目から「赤経[0.1 秒]、赤緯[秒角]、名前（/ 区切り）、長径[0.1 分角]、短径[0.1 分角]、向き[度]」。
/// </remarks>
public sealed class DeepSkyCatalog
{
    public const string DefaultPath = @"C:\Program Files\astap\deep_sky.csv";

    private static readonly Dictionary<string, DeepSkyCatalog> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheGate = new();

    public IReadOnlyList<SkyObject> Objects { get; }
    public string Source { get; }

    private DeepSkyCatalog(IReadOnlyList<SkyObject> objects, string source)
    {
        Objects = objects;
        Source = source;
    }

    /// <summary>読み込む（同じファイルは一度だけ読む）。見つからなければ null。</summary>
    public static DeepSkyCatalog? Load(string? path = null)
    {
        path ??= DefaultPath;
        lock (CacheGate)
        {
            if (Cache.TryGetValue(path, out var c)) return c;
            if (!File.Exists(path)) return null;
            c = new DeepSkyCatalog(Parse(File.ReadLines(path, Encoding.UTF8)), path);
            Cache[path] = c;
            return c;
        }
    }

    internal static List<SkyObject> Parse(IEnumerable<string> lines)
    {
        var list = new List<SkyObject>();
        foreach (var line in lines.Skip(2))
        {
            var p = line.Split(',');
            if (p.Length < 3) continue;
            if (!int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ra)) continue;
            if (!int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec)) continue;
            var names = p[2].Split('/', StringSplitOptions.RemoveEmptyEntries).Select(n => n.Replace('_', ' ').Trim()).Where(n => n.Length > 0).ToList();
            if (names.Count == 0 || names[0].StartsWith("NP ") || names[0].StartsWith("SP ")) continue;   // 天の極の目印は除く
            double Num(int i) => p.Length > i && double.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
            double major = Num(3) / 10, minor = Num(4) / 10, pa = Num(5);
            if (minor <= 0) minor = major;
            list.Add(new SkyObject(ra / 10.0 / 3600 * 15, dec / 3600.0, names, major, minor, pa, KindOf(names, major)));
        }
        return list;
    }

    internal static SkyObjectKind KindOf(IReadOnlyList<string> names, double major)
    {
        var n0 = names[0];
        // 「M」＋数字だけ（M1〜M110）。M1-92・M2-50 などはミンコフスキーの惑星状星雲で、メシエではない
        if (names.Any(n => n.Length > 1 && n[0] == 'M' && n.Skip(1).All(char.IsDigit))) return SkyObjectKind.Messier;
        if (names.Any(n => n.StartsWith("NGC") || n.StartsWith("IC"))) return SkyObjectKind.NgcIc;
        if (n0.StartsWith("PK") || n0.StartsWith("PN")) return SkyObjectKind.Planetary;
        if (n0.StartsWith("Sh2") || n0.StartsWith("vdB") || n0.StartsWith("LDN") || n0.StartsWith("LBN") || (n0.StartsWith('B') && n0.Length > 1 && char.IsDigit(n0[1]))) return SkyObjectKind.Nebula;
        if (n0.StartsWith("PGC") || n0.StartsWith("UGC") || n0.StartsWith("LEDA") || n0.StartsWith("MCG") || n0.StartsWith("CGCG") || n0.StartsWith("ESO")) return SkyObjectKind.Galaxy;
        // 固有名の恒星は「名前/α_Ori」のようにギリシャ文字の名前を持ち、大きさが無い
        if (major <= 0 && names.Any(n => n.Length > 0 && n[0] is >= 'α' and <= 'ω')) return SkyObjectKind.Star;
        return SkyObjectKind.Other;
    }
}
