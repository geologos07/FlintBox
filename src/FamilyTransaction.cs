// SPDX-License-Identifier: MPL-2.0
using System.IO;

namespace FlintBox;

internal enum FamilyChangeStatus { Forbidden, Stale, Busy, Unchanged, Conflict, Confirmed, Restored, Unknown }
internal enum FamilyWriteReply { Accepted, Conflict, Forbidden }

// Revision includes any dependencies (ACL, clock or exit catalog) that must
// remain valid at the exact moment the transport writes.
internal sealed record FamilyRevision<T>(string Revision, T Value, bool Effective = true);
internal sealed record FamilyChangePlan<T>(FamilyRevision<T> Before, T Desired, DateTimeOffset ExpiresAt);

internal interface IFamilyChangeTransport<T>
{
    Task<FamilyRevision<T>> Read(CancellationToken token);
    Task<FamilyWriteReply> CompareAndWrite(string expectedRevision, T value, CancellationToken token);
}

internal sealed class FamilyTransaction<T>(IFamilyChangeTransport<T> transport,
    Func<bool> permitted, TimeProvider clock)
{
    private int busy;
    private bool uncertain;
    internal FamilyRevision<T>? LastVerified { get; private set; }
    internal bool Dispatched { get; private set; }

    internal Task<FamilyChangeStatus> Apply(FamilyChangePlan<T> plan, CancellationToken token) =>
        Change(plan, FamilyChangeStatus.Confirmed, token);

    internal Task<FamilyChangeStatus> Restore(FamilyRevision<T> verifiedCurrent, T original,
        DateTimeOffset expiresAt, CancellationToken token) =>
        Change(new(verifiedCurrent, original, expiresAt), FamilyChangeStatus.Restored, token);

    internal async Task<FamilyRevision<T>> Reconcile(CancellationToken token)
    {
        if (Interlocked.Exchange(ref busy, 1) != 0)
            throw new InvalidOperationException("Семейный сервис уже выполняет операцию.");
        try
        {
            LastVerified = null;
            Dispatched = false;
            token.ThrowIfCancellationRequested();
            var actual = await transport.Read(token);
            token.ThrowIfCancellationRequested();
            if (!KnownRevision(actual.Revision))
                throw new InvalidDataException("Семейный сервис не вернул ревизию.");
            if (actual.Effective) uncertain = false;
            return actual;
        }
        finally { Volatile.Write(ref busy, 0); }
    }

    private async Task<FamilyChangeStatus> Change(FamilyChangePlan<T> plan, FamilyChangeStatus completed,
        CancellationToken token)
    {
        if (Interlocked.Exchange(ref busy, 1) != 0) return FamilyChangeStatus.Busy;
        try
        {
            LastVerified = null;
            Dispatched = false;
            if (uncertain) return FamilyChangeStatus.Unknown;
            if (!permitted()) return FamilyChangeStatus.Forbidden;
            if (!KnownRevision(plan.Before.Revision) || clock.GetUtcNow() >= plan.ExpiresAt)
                return FamilyChangeStatus.Stale;
            token.ThrowIfCancellationRequested();
            var actual = await transport.Read(token);
            token.ThrowIfCancellationRequested();
            if (actual.Revision != plan.Before.Revision ||
                !EqualityComparer<T>.Default.Equals(actual.Value, plan.Before.Value) ||
                clock.GetUtcNow() >= plan.ExpiresAt) return FamilyChangeStatus.Stale;
            if (!permitted()) return FamilyChangeStatus.Forbidden;
            if (!actual.Effective) return FamilyChangeStatus.Unknown;
            if (EqualityComparer<T>.Default.Equals(actual.Value, plan.Desired)) return FamilyChangeStatus.Unchanged;

            uncertain = true;
            Dispatched = true;
            try
            {
                var reply = await transport.CompareAndWrite(actual.Revision, plan.Desired, token);
                if (reply is FamilyWriteReply.Conflict or FamilyWriteReply.Forbidden)
                {
                    uncertain = false;
                    return reply == FamilyWriteReply.Conflict ? FamilyChangeStatus.Conflict : FamilyChangeStatus.Forbidden;
                }

                if (reply != FamilyWriteReply.Accepted) return FamilyChangeStatus.Unknown;
                var readback = await transport.Read(token);
                token.ThrowIfCancellationRequested();
                if (!readback.Effective || !KnownRevision(readback.Revision) || readback.Revision == actual.Revision ||
                    !EqualityComparer<T>.Default.Equals(readback.Value, plan.Desired))
                    return FamilyChangeStatus.Unknown;
                uncertain = false;
                LastVerified = readback;
                return completed;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or InvalidOperationException)
            {
                return FamilyChangeStatus.Unknown;
            }
        }
        finally { Volatile.Write(ref busy, 0); }
    }

    private static bool KnownRevision(string revision) =>
        !string.IsNullOrWhiteSpace(revision) && revision.Length <= 256 && !revision.Any(char.IsControl);
}
