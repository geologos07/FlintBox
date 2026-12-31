// SPDX-License-Identifier: MPL-2.0
using System.Collections.Immutable;

namespace FlintBox;

internal enum FamilyAclDecision { Unknown, Allowed, Denied }
internal enum FamilyAccessDecision { UnknownIdentity, UnknownAcl, UnknownClock, UnknownContent, Allowed, AclDenied, ContentDenied, ScheduleDenied }

internal sealed record FamilyDowntime
{
    internal FamilyDowntime(DayOfWeek day, TimeOnly start, TimeOnly end)
    {
        if (!Enum.IsDefined(day))
            throw new ArgumentOutOfRangeException(nameof(day));
        if (start == end)
            throw new ArgumentException("Укажите разные моменты начала и окончания ограничения.", nameof(end));
        Day = day;
        Start = start;
        End = end;
    }

    internal DayOfWeek Day { get; }
    internal TimeOnly Start { get; }
    internal TimeOnly End { get; }

    internal bool Contains(DateTimeOffset routerClock)
    {
        // The supplied offset is the router's confirmed local offset at this instant.
        var localTime = TimeOnly.FromDateTime(routerClock.DateTime);
        if (Start < End)
            return routerClock.DayOfWeek == Day && localTime >= Start && localTime < End;

        var nextDay = (DayOfWeek)(((int)Day + 1) % 7);
        return (routerClock.DayOfWeek == Day && localTime >= Start) ||
            (routerClock.DayOfWeek == nextDay && localTime < End);
    }
}

internal sealed class FamilyProfile(
    IEnumerable<string> blockedCategories,
    IEnumerable<FamilyDowntime> downtime) : IEquatable<FamilyProfile>
{
    public bool Equals(FamilyProfile? other) => other!=null &&
        BlockedCategories.SetEquals(other.BlockedCategories) && Downtime.SequenceEqual(other.Downtime);
    public override bool Equals(object? other)=>other is FamilyProfile value && Equals(value);
    public override int GetHashCode()
    {
        var hash=new HashCode();
        foreach(var c in BlockedCategories.Order(StringComparer.Ordinal))hash.Add(c);
        foreach(var d in Downtime)hash.Add(d);
        return hash.ToHashCode();
    }
    internal ImmutableHashSet<string> BlockedCategories { get; } =
        blockedCategories.ToImmutableHashSet(StringComparer.Ordinal);
    internal ImmutableArray<FamilyDowntime> Downtime { get; } = [.. downtime];
}

internal enum FamilyAssignment { Assigned, Unchanged, IdentityUnconfirmed }

internal sealed class FamilyRestrictions
{
    private readonly ImmutableDictionary<string, FamilyProfile> profiles;

    internal FamilyRestrictions() : this(ImmutableDictionary.Create<string, FamilyProfile>(StringComparer.Ordinal)) { }

    private FamilyRestrictions(ImmutableDictionary<string, FamilyProfile> profiles) => this.profiles = profiles;

    internal (FamilyRestrictions Restrictions, FamilyAssignment Result) Assign(
        IEnumerable<string> verifiedClientIds, FamilyProfile profile)
    {
        var clients = verifiedClientIds.Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (clients.Length != 1 || string.IsNullOrWhiteSpace(clients[0]))
            return (this, FamilyAssignment.IdentityUnconfirmed);

        if (profiles.TryGetValue(clients[0], out var existing) &&
            existing.BlockedCategories.SetEquals(profile.BlockedCategories) &&
            existing.Downtime.ToHashSet().SetEquals(profile.Downtime))
            return (this, FamilyAssignment.Unchanged);

        return (new FamilyRestrictions(profiles.SetItem(clients[0], profile)), FamilyAssignment.Assigned);
    }

    internal FamilyAccessDecision Evaluate(
        string? verifiedClientId, FamilyAclDecision acl, string? contentCategory, DateTimeOffset? routerClock)
    {
        if (acl == FamilyAclDecision.Denied)
            return FamilyAccessDecision.AclDenied;
        if (string.IsNullOrWhiteSpace(verifiedClientId))
            return FamilyAccessDecision.UnknownIdentity;

        if (profiles.TryGetValue(verifiedClientId, out var profile))
        {
            if (contentCategory is not null && profile.BlockedCategories.Contains(contentCategory))
                return FamilyAccessDecision.ContentDenied;
            if (routerClock is { } time && profile.Downtime.Any(window => window.Contains(time)))
                return FamilyAccessDecision.ScheduleDenied;
            if (routerClock is null && profile.Downtime.Length > 0)
                return FamilyAccessDecision.UnknownClock;
            if (contentCategory is null && profile.BlockedCategories.Count > 0)
                return FamilyAccessDecision.UnknownContent;
        }

        return acl == FamilyAclDecision.Allowed ? FamilyAccessDecision.Allowed : FamilyAccessDecision.UnknownAcl;
    }
}

internal sealed record AghPeriod
{
    internal AghPeriod(DateTimeOffset start, DateTimeOffset end)
    {
        if (start >= end)
            throw new ArgumentOutOfRangeException(nameof(end));
        Start = start;
        End = end;
    }

    internal DateTimeOffset Start { get; }
    internal DateTimeOffset End { get; }
}

// A null ProfileId denotes global scope. Only an authorized caller may supply access permissions.
internal sealed record AghStatisticsAccess(string? ProfileId, bool ReadAggregate, bool ReadDetails);
internal sealed record AghRankingRow(string Label, long Count);
internal sealed record AghStatisticsSample(
    AghPeriod Period, string? ProfileId, string? Unit, long? Total, ImmutableArray<AghRankingRow>? Rankings);

internal enum AghDataStatus { Forbidden, Unavailable, Available }

internal sealed record AghStatisticsView(
    AghPeriod Period,
    string? Unit,
    AghDataStatus AggregateStatus,
    long? Total,
    AghDataStatus RankingStatus,
    ImmutableArray<AghRankingRow>? Rankings)
{
    internal static AghStatisticsView Create(AghPeriod period, AghStatisticsAccess access, AghStatisticsSample? sample)
    {
        if (sample is null || sample.Period != period || !StringComparer.Ordinal.Equals(sample.ProfileId, access.ProfileId))
            sample = null;

        long? total = access.ReadAggregate && sample?.Total is long count && count >= 0 ? count : null;
        ImmutableArray<AghRankingRow>? rankings = null;
        if (access.ReadDetails && sample?.Rankings is { IsDefault: false } rows &&
            rows.All(row => row.Count >= 0 && !string.IsNullOrWhiteSpace(row.Label)))
        {
            rankings = rows.OrderByDescending(row => row.Count).ThenBy(row => row.Label, StringComparer.Ordinal).ToImmutableArray();
        }

        return new(period, total is not null || rankings is not null ? sample!.Unit : null,
            Status(access.ReadAggregate, total is not null), total,
            Status(access.ReadDetails, rankings is not null), rankings);
    }

    private static AghDataStatus Status(bool permitted, bool known) =>
        !permitted ? AghDataStatus.Forbidden : known ? AghDataStatus.Available : AghDataStatus.Unavailable;
}
