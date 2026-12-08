using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace HDMICapture.Core.Astrometry;

/// <summary>ヘッダーの1項目（FITS のカード、XISF の FITSKeyword）。</summary>
public sealed record HeaderCard(string Key, string? Value, string? Comment, bool IsString);

/// <summary>
/// 画像ファイルのヘッダー（FITS キーワード）。XISF の FITSKeyword もここに入れる。
/// キーは大文字で比較する。同じキーが複数あれば最初のものを使う（HISTORY・COMMENT は除く）。
/// </summary>
public sealed class FitsHeader
{
    private readonly List<HeaderCard> _cards = new();
    private readonly Dictionary<string, HeaderCard> _index = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<HeaderCard> Cards => _cards;

    /// <summary>XISF の Property など、FITS キーワード以外の付加情報（id → 値）。</summary>
    public Dictionary<string, string> Properties { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Add(HeaderCard card)
    {
        _cards.Add(card);
        if (card.Key is "HISTORY" or "COMMENT" or "") return;
        _index.TryAdd(card.Key, card);
    }

    /// <summary>同じキーがあれば置き換える（無ければ追加）。</summary>
    public void Set(HeaderCard card)
    {
        if (_index.TryGetValue(card.Key, out var old)) _cards.Remove(old);
        _index.Remove(card.Key);
        Add(card);
    }

    public bool Contains(string key) => _index.ContainsKey(key);

    public string? GetString(string key)
        => _index.TryGetValue(key, out var c) ? c.Value : null;

    public double? GetDouble(string key)
    {
        var s = GetString(key);
        if (string.IsNullOrWhiteSpace(s)) return null;
        // FITS では指数に D を使うことがある
        s = s.Trim().Replace('D', 'E').Replace('d', 'e');
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    public int? GetInt(string key)
    {
        var d = GetDouble(key);
        return d is { } v && Math.Abs(v - Math.Round(v)) < 1e-9 && v is >= int.MinValue and <= int.MaxValue ? (int)Math.Round(v) : null;
    }

    public bool? GetBool(string key)
    {
        var s = GetString(key)?.Trim();
        return s switch
        {
            "T" or "true" or "True" or "TRUE" => true,
            "F" or "false" or "False" or "FALSE" => false,
            _ => null,
        };
    }
}
