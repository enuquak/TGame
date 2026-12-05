using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace TGame;

public sealed record RankGift
{
    public int ThroughRank { get; init; }
    public string ItemId { get; init; } = "";
    public int Quantity { get; init; }
}

public sealed record HarvestPeriod(string Board, string Period, string Name, long Start, long End,
    string ItemId, int PointsPerUnit, IReadOnlyList<RankGift> Rewards)
{
    public string Key => Board + "/" + Period;
    public bool Contains(long utcMilliseconds) => Start <= utcMilliseconds && utcMilliseconds < End;
}

internal sealed class HarvestPeriodOptions
{
    public string Name { get; init; } = "";
    public string StartUtc { get; init; } = "";
    public string EndUtc { get; init; } = "";
    public string ItemId { get; init; } = "";
    public int PointsPerUnit { get; init; }
    public RankGift[] Rewards { get; init; } = [];
}

public sealed partial class ServerConfiguration
{
    public IReadOnlyList<HarvestPeriod> Activities { get; }

    private static IReadOnlyList<HarvestPeriod> ParseActivities(
        Dictionary<string, Dictionary<string, HarvestPeriodOptions>> boards, IReadOnlyDictionary<string, string> items)
    {
        static bool Valid(string id) => id.Length is > 0 and <= 48 &&
            id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
        static long Utc(string text)
        {
            string[] formats = ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFF'Z'"];
            if (!DateTimeOffset.TryParseExact(text, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value))
            {
                throw new InvalidDataException("Activity times require UTC ISO timestamps ending in Z.");
            }
            return value.ToUnixTimeMilliseconds();
        }

        var result = new List<HarvestPeriod>();
        foreach (var (board, seasons) in boards ?? throw new InvalidDataException("Missing activities mapping."))
        {
            if (!Valid(board) || seasons is null || seasons.Count == 0)
            {
                throw new InvalidDataException($"Invalid activity {board}.");
            }
            foreach (var (period, rule) in seasons)
            {
                if (!Valid(period) ||
                    rule is null ||
                    string.IsNullOrWhiteSpace(rule.Name) ||
                    rule.Name.Length > 60 ||
                    string.IsNullOrEmpty(rule.ItemId) ||
                    !items.ContainsKey(rule.ItemId) ||
                    rule.PointsPerUnit <= 0 ||
                    rule.Rewards is not { Length: > 0 })
                {
                    throw new InvalidDataException($"Invalid harvest rule {board}/{period}.");
                }
                int previous = 0;
                foreach (var reward in rule.Rewards)
                {
                    if (reward is null ||
                        reward.ThroughRank <= previous ||
                        string.IsNullOrEmpty(reward.ItemId) ||
                        !items.ContainsKey(reward.ItemId) ||
                        reward.Quantity <= 0)
                    {
                        throw new InvalidDataException($"Invalid rank reward {board}/{period}.");
                    }
                    previous = reward.ThroughRank;
                }

                var window = new HarvestPeriod(board, period, rule.Name, Utc(rule.StartUtc), Utc(rule.EndUtc),
                    rule.ItemId, rule.PointsPerUnit, Array.AsReadOnly(rule.Rewards));
                if (window.End <= window.Start || result.Any(p => p.Board == board && p.Start < window.End && window.Start < p.End))
                {
                    throw new InvalidDataException($"Empty or overlapping activity {window.Key}.");
                }
                result.Add(window);
            }
        }
        return result.AsReadOnly();
    }
}
