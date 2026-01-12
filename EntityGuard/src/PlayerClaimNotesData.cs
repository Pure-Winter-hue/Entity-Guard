using System;
using System.Collections.Generic;

namespace EntityGuard
{
    /// <summary>
    /// Stored in ModData/EntityGuard/<WorldFolder>/PlayerNotes/Player'sName.json (server-side; works in singleplayer).
    /// Keeps player-entered claim labels/notes decoupled from the binary savegame data.
    /// </summary>
    public class PlayerClaimNotesData
    {
        public int Version { get; set; } = 1;

        public string PlayerUid { get; set; }
        public string PlayerName { get; set; }

        public Dictionary<string, ClaimNotes> NotesByGuid { get; set; } = new Dictionary<string, ClaimNotes>(StringComparer.Ordinal);
    }

    public class ClaimNotes
    {
        public string Name { get; set; }
        public string Appearance { get; set; }
        public string Wearing { get; set; }
    }
}
