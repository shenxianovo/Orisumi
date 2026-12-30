using System.Security.Cryptography;

namespace Orisumi.Capture.Storage;

public readonly record struct SegmentVersion(int Revision, bool Sealed, long Seq, long WriteVersion);

public enum ReplacementAction { Skip, Install, Refuse }
public enum ReplacementRefusal { OlderRevision, AlreadySealed, SealedDigestMismatch, OlderSequence, OlderWriteVersion }

public readonly record struct SegmentReplacement(ReplacementAction Action, ReplacementRefusal? Reason = null)
{
    // The caller checks stream, host, segment number and month. Only equal sealed revisions need file hashes.
    public static SegmentReplacement Compare(SegmentVersion? local, SegmentVersion incoming,
        Func<string> localSha256, Func<string> incomingSha256, bool skipOlder = false)
    {
        if (local is not { } current || incoming.Revision > current.Revision) return new(ReplacementAction.Install);
        if (incoming.Revision < current.Revision)
            return skipOlder ? new(ReplacementAction.Skip) : new(ReplacementAction.Refuse, ReplacementRefusal.OlderRevision);
        if (current.Sealed)
        {
            if (!incoming.Sealed)
            {
                if (!skipOlder) return new(ReplacementAction.Refuse, ReplacementRefusal.AlreadySealed);
                if (incoming.Seq > current.Seq) return new(ReplacementAction.Refuse, ReplacementRefusal.OlderSequence);
                if (incoming.WriteVersion > current.WriteVersion) return new(ReplacementAction.Refuse, ReplacementRefusal.OlderWriteVersion);
                return new(ReplacementAction.Skip);
            }
            return localSha256() == incomingSha256()
                ? new(ReplacementAction.Skip)
                : new(ReplacementAction.Refuse, ReplacementRefusal.SealedDigestMismatch);
        }
        // A peer may have an older hot copy. A seal or conflicting progress still needs validation.
        if (skipOlder && !incoming.Sealed && incoming.Seq <= current.Seq && incoming.WriteVersion <= current.WriteVersion)
            return new(ReplacementAction.Skip);
        if (incoming.Seq < current.Seq) return new(ReplacementAction.Refuse, ReplacementRefusal.OlderSequence);
        if (incoming.WriteVersion < current.WriteVersion) return new(ReplacementAction.Refuse, ReplacementRefusal.OlderWriteVersion);
        // Confirmation-only writes can advance write_version without changing seq.
        return new(incoming.Sealed || incoming.WriteVersion > current.WriteVersion ? ReplacementAction.Install : ReplacementAction.Skip);
    }

    public static string Digest(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }
}
