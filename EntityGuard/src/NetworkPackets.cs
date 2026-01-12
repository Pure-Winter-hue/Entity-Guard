using System.Collections.Generic;
using ProtoBuf;

namespace EntityGuard
{
    [ProtoContract]
    public class EgListRequest
    {
    }

    [ProtoContract]
    public class EgListResponse
    {
        [ProtoMember(1)]
        public List<EgEntry> Entries { get; set; } = new List<EgEntry>();
    }

    [ProtoContract]
    public class EgEntry
    {
        [ProtoMember(1)] public string EgGuid { get; set; }
        [ProtoMember(2)] public string DisplayName { get; set; }
        [ProtoMember(3)] public string EntityCode { get; set; }

        [ProtoMember(10)] public string OwnerUid { get; set; }
        [ProtoMember(11)] public string OwnerName { get; set; }

        // Optional user-provided notes (<= 100 chars each)
        [ProtoMember(12)] public string NoteName { get; set; }
        [ProtoMember(13)] public string NoteAppearance { get; set; }
        [ProtoMember(14)] public string NoteWearing { get; set; }

        [ProtoMember(4)] public double SavedX { get; set; }
        [ProtoMember(5)] public double SavedY { get; set; }
        [ProtoMember(6)] public double SavedZ { get; set; }

        [ProtoMember(7)] public bool IsPresent { get; set; }
        [ProtoMember(8)] public bool MarkedDead { get; set; }
        [ProtoMember(9)] public double LastSnapshotAgeSeconds { get; set; }
    }

    [ProtoContract]
    public class EgClaimInfoOpen
    {
        [ProtoMember(1)] public string EgGuid { get; set; }
        [ProtoMember(2)] public string DisplayName { get; set; }
        [ProtoMember(3)] public string NoteName { get; set; }
        [ProtoMember(4)] public string NoteAppearance { get; set; }
        [ProtoMember(5)] public string NoteWearing { get; set; }
    }

    [ProtoContract]
    public class EgClaimInfoSubmit
    {
        [ProtoMember(1)] public string EgGuid { get; set; }
        [ProtoMember(2)] public string NoteName { get; set; }
        [ProtoMember(3)] public string NoteAppearance { get; set; }
        [ProtoMember(4)] public string NoteWearing { get; set; }
    }

[ProtoContract]
    public class EgSpawnRequest
    {
        [ProtoMember(1)] public string EgGuid { get; set; }
    }

    // Teleport only: moves the currently loaded entity instance to its saved position.
    // Does NOT spawn from snapshot.
    [ProtoContract]
    public class EgTeleportRequest
    {
        [ProtoMember(1)] public string EgGuid { get; set; }
    }

    [ProtoContract]
    public class EgUnclaimRequest
    {
        [ProtoMember(1)] public string EgGuid { get; set; }
    }

    

[ProtoContract]
public class EgAdminListRequest
{
}

[ProtoContract]
public class EgAdminListResponse
{
    [ProtoMember(1)]
    public List<EgEntry> Entries { get; set; } = new List<EgEntry>();
}



    // -----------------------
    // Admin filtering/index
    // -----------------------

    [ProtoContract]
    public class EgAdminIndexRequest
    {
    }

    [ProtoContract]
    public class EgAdminOwnerInfo
    {
        [ProtoMember(1)] public string OwnerUid { get; set; }
        [ProtoMember(2)] public string OwnerName { get; set; }
        [ProtoMember(3)] public int ClaimCount { get; set; }
    }

    [ProtoContract]
    public class EgAdminIndexResponse
    {
        [ProtoMember(1)] public List<EgAdminOwnerInfo> Owners { get; set; } = new List<EgAdminOwnerInfo>();

        // Distinct entity codes (species) across all claims.
        [ProtoMember(2)] public List<string> Species { get; set; } = new List<string>();
    }

    // Query entries by owner and/or entity code.
    // Empty/null fields mean "no filter" for that dimension.
    [ProtoContract]
    public class EgAdminQueryRequest
    {
        [ProtoMember(1)] public string OwnerUid { get; set; }
        [ProtoMember(2)] public string EntityCode { get; set; }
    }
[ProtoContract]
public class EgAdminSpawnRequest
{
    [ProtoMember(1)] public string EgGuid { get; set; }

    // If true, perform the action at the admin's current position instead of the saved claim position.
    [ProtoMember(2)] public bool ToAdmin { get; set; }
}

[ProtoContract]
public class EgAdminTeleportRequest
{
    [ProtoMember(1)] public string EgGuid { get; set; }

    // If true, perform the action at the admin's current position instead of the saved claim position.
    [ProtoMember(2)] public bool ToAdmin { get; set; }
}


[ProtoContract]
public class EgAdminUnclaimRequest
{
    [ProtoMember(1)] public string EgGuid { get; set; }
}


[ProtoContract]
public class EgOpenGui
{
}

    [ProtoContract]
    public class EgActionResponse
    {
        [ProtoMember(1)] public bool Success { get; set; }
        [ProtoMember(2)] public string Message { get; set; }
    }
}
