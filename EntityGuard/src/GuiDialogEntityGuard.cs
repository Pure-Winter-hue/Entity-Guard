using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace EntityGuard.src
{
    public class GuiDialogEntityGuard : GuiDialog
    {
        public override string ToggleKeyCombinationCode => null;

        readonly IClientNetworkChannel channel;

        List<EgEntry> entries = new List<EgEntry>();
        List<EgEntry> adminEntries = new List<EgEntry>();

        bool adminMode = false;

        // Keep selections separate for My/Admin views.
        int mySelectedIndex = 0;
        int adminSelectedIndex = 0;

        // Search state
        string mySearchText = "";
        string adminSearchText = "";

        // Admin filtering state (do not pre-load the whole list)
        List<EgAdminOwnerInfo> adminOwners = new List<EgAdminOwnerInfo>();
        List<string> adminAllSpecies = new List<string>();

        // Current admin filter selections
        string adminOwnerUidFilter = "";
        string adminSpeciesFilter = "";

        // Cache: loaded full admin list (only fetched on-demand when searching with no user/species selected)
        List<EgEntry> adminAllEntriesCache = null;

        enum AdminLoadKind { None, FullAll, OwnerList, SpeciesList }
        AdminLoadKind pendingAdminLoadKind = AdminLoadKind.None;

        // My list paging controlled by scrollbar
        int myStartIndex = 0;
        float myScrollPos = 0f;
        bool suppressMyScrollCallback = false;

        // Admin list paging controlled by scrollbar
        int adminStartIndex = 0;
        float adminScrollPos = 0f;
        bool suppressAdminScrollCallback = false;

        // Re-entrancy guard: some GUI elements (notably scrollbars) may invoke callbacks during Compose().
        // If those callbacks rebuild the dialog we can end up in infinite recursion and a hard crash.
        bool isSettingUpDialog = false;

        string statusLine = "Loading...";

        // Keep this small enough that the richtext list never bleeds into the dropdown/buttons.
        const int MyPageSizeConst = 9;
        const int AdminPageSizeConst = 8;

        public GuiDialogEntityGuard(ICoreClientAPI capi, IClientNetworkChannel channel) : base(capi)
        {
            this.channel = channel;
            SetupDialog();
        }

void SafeSend<T>(T packet)
{
    if (channel == null || packet == null) return;
    try
    {
        channel.SendPacket(packet);
    }
    catch (Exception e)
    {
        capi?.Logger?.Error("[EntityGuard] SendPacket failed: {0}", e);
        statusLine = "Network error (see log).";
        if (IsOpened()) SetupDialog();
    }
}



        public void RequestRefresh()
        {
            statusLine = "Loading...";
            if (IsOpened()) SetupDialog();

            SafeSend(new EgListRequest());
            if (adminMode) SafeSend(new EgAdminIndexRequest());
        }


        void ResetAdminView()
        {
            adminEntries = new List<EgEntry>();
            adminOwnerUidFilter = "";
            adminSpeciesFilter = "";
            adminSearchText = "";
            adminStartIndex = 0;
            adminScrollPos = 0f;
            adminSelectedIndex = 0;
            pendingAdminLoadKind = AdminLoadKind.None;
            adminAllEntriesCache = null;
        }


        public void SetEntries(List<EgEntry> newEntries)
        {
            entries = newEntries ?? new List<EgEntry>();
            if (mySelectedIndex >= entries.Count) mySelectedIndex = Math.Max(0, entries.Count - 1);

            // Keep scroll sane when lists shrink.
            myStartIndex = Math.Max(0, Math.Min(myStartIndex, GetMyMaxStart()));

            statusLine = entries.Count == 0
                ? "No claimed entities yet. Use the Entity Deed on an entity to claim it."
                : $"Loaded {entries.Count} claimed entities.";

            if (IsOpened()) SetupDialog();
        }

        public void SetAdminIndex(EgAdminIndexResponse packet)
        {
            adminOwners = packet?.Owners ?? new List<EgAdminOwnerInfo>();
            adminAllSpecies = packet?.Species ?? new List<string>();

            statusLine = $"Admin filters loaded: {adminOwners.Count} users, {adminAllSpecies.Count} species.";
            if (IsOpened()) SetupDialog();
        }



        public void SetAdminEntries(List<EgEntry> newEntries)
        {
            var list = newEntries ?? new List<EgEntry>();

            // Route the response into the correct local store.
            switch (pendingAdminLoadKind)
            {
                case AdminLoadKind.FullAll:
                    adminAllEntriesCache = list;
                    adminEntries = adminAllEntriesCache;
                    break;

                case AdminLoadKind.OwnerList:
                case AdminLoadKind.SpeciesList:
                case AdminLoadKind.None:
                default:
                    adminEntries = list;
                    break;
            }

            pendingAdminLoadKind = AdminLoadKind.None;

            if (adminSelectedIndex >= adminEntries.Count) adminSelectedIndex = Math.Max(0, adminEntries.Count - 1);

            // Clamp paging
            adminStartIndex = Math.Max(0, Math.Min(adminStartIndex, GetAdminMaxStart()));

            if (adminEntries.Count == 0)
            {
                // In the new admin flow, an empty list is often intentional (no filter selected yet).
                statusLine = string.IsNullOrWhiteSpace(adminOwnerUidFilter) && string.IsNullOrWhiteSpace(adminSpeciesFilter) && string.IsNullOrWhiteSpace(adminSearchText)
                    ? "Admin list: pick a user/species or type to search."
                    : "Admin list: no matches (or you lack privileges).";
            }
            else
            {
                statusLine = $"Admin list loaded {adminEntries.Count} claimed entities.";
            }

            if (IsOpened()) SetupDialog();
        }

        public void ShowServerMessage(string message, bool success)
        {
            statusLine = (success ? "✓ " : "✖ ") + (message ?? "");
            if (IsOpened()) SetupDialog();
        }

        void SetupDialog()
        {
            const int StatusH = 35;
            const int StatusGap = 10;
            const int BottomPad = 10;

            int width = 650;

            // Guard against callbacks firing during Compose() causing re-entrancy.
            if (isSettingUpDialog) return;
            isSettingUpDialog = true;
            try
            {
                var dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);

                // Height must accommodate the selectable list + info panel + buttons.
                double lastButtonBottomY = adminMode
                    ? (480.0 + 30.0)   // admin: btnRowY2 + btnHeight
                    : (395.0 + 30.0);  // my: btnRowY1 + btnHeight

                double statusY = lastButtonBottomY + StatusGap;

                // Make the dialog tall enough to include the status line under buttons
                int height = (int)Math.Ceiling(statusY + StatusH + BottomPad);

                var statusBounds = ElementBounds.Fixed(0, statusY, width - 20, StatusH);

                var bgBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
                bgBounds.BothSizing = ElementSizing.FitToChildren;

                var innerBounds = ElementBounds.Fixed(0, GuiStyle.TitleBarHeight, width, height);
                bgBounds.WithChildren(innerBounds);

                // Tabs + refresh - smaller
                var tabMy = ElementBounds.Fixed(0, 10, 180, 30);
                var tabAdmin = ElementBounds.Fixed(185, 10, 180, 30);
                var btnRefresh = ElementBounds.Fixed(width - 100, 10, 80, 30);


                SingleComposer = capi.Gui.CreateCompo("entityguard-dialog", dialogBounds)
                    .AddShadedDialogBG(bgBounds)
                    .AddDialogTitleBar("Entity Guard", OnTitleBarCloseClicked)
                    .BeginChildElements(innerBounds)
                        .AddButton("My Entities", () => { adminMode = false; RequestRefresh(); return true; }, tabMy, EnumButtonStyle.Normal, "eg-tab-my")
                        .AddButton("Admin List", () => { adminMode = true; ResetAdminView(); RequestRefresh(); return true; }, tabAdmin, EnumButtonStyle.Normal, "eg-tab-admin")
                        .AddButton("Refresh", OnRefreshClicked, btnRefresh, EnumButtonStyle.Normal, "eg-refresh");

                if (!adminMode)
                {
                    ComposeMyView(width, height);
                }
                else
                {
                    ComposeAdminView(width, height);
                }

                SingleComposer
                    .AddRichtext(GetStatusVtml(), CairoFont.WhiteSmallText(), statusBounds, "eg-status")
                    .EndChildElements()
                    .Compose();
                // Re-apply persisted search text AFTER Compose() (elements exist only then).
                try
                {
                    if (!adminMode)
                    {
                        SingleComposer.GetTextInput("eg-my-search")?.SetValue(mySearchText ?? "");
                    }
                    else
                    {
                        SingleComposer.GetTextInput("eg-admin-search")?.SetValue(adminSearchText ?? "");
                    }
                }
                catch
                {
                    // Safety: never let GUI init throw and crash the client.
                }


                try
                {
                    UpdateScrollbarsAfterCompose();
                }
                catch
                {
                    // non-fatal
                }

            }
            finally
            {
                isSettingUpDialog = false;
            }

        }

        void UpdateScrollbarsAfterCompose()
        {
            if (SingleComposer == null) return;

            // My list scrollbar
            try
            {
                var filteredMy = GetFiltered(entries, mySearchText);
                int total = filteredMy?.Count ?? 0;
                int visible = GetMyPageSize();
                int maxStart = Math.Max(0, total - visible);

                float pos = maxStart <= 0 ? 0f : (float)myStartIndex / (float)maxStart;
                pos = Clamp01(pos);
                myScrollPos = pos;

                var sb = TryGetScrollbar("eg-my-scroll");
                if (sb != null)
                {
                    suppressMyScrollCallback = true;
                    try { ConfigureScrollbar(sb, total, visible, pos); }
                    finally { suppressMyScrollCallback = false; }
                }
            }
            catch { }

            // Admin list scrollbar
            try
            {
                var filteredAd = GetAdminFilteredList();
                int total = filteredAd?.Count ?? 0;
                int visible = GetAdminPageSize();
                int maxStart = Math.Max(0, total - visible);

                float pos = maxStart <= 0 ? 0f : (float)adminStartIndex / (float)maxStart;
                pos = Clamp01(pos);
                adminScrollPos = pos;

                var sb = TryGetScrollbar("eg-admin-scroll");
                if (sb != null)
                {
                    suppressAdminScrollCallback = true;
                    try { ConfigureScrollbar(sb, total, visible, pos); }
                    finally { suppressAdminScrollCallback = false; }
                }
            }
            catch { }
        }

        static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            if (v > 1f) return 1f;
            return v;
        }

        
void ConfigureScrollbar(object scrollbar, int totalItems, int visibleItems, float pos01)
{
    if (scrollbar == null) return;

    // VS scrollbar APIs vary a bit across versions:
    // - some treat "heights" as pixels
    // - others treat them as abstract units
    // Using item-count units works fine as long as we also interpret callback values robustly.
    float total = Math.Max(1, totalItems);
    float visible = Math.Max(1, Math.Min(visibleItems <= 0 ? 1 : visibleItems, total));

    // Normalize/clamp requested position
    if (pos01 < 0f) pos01 = 0f;
    if (pos01 > 1f) pos01 = 1f;

    // Common method shapes across VS versions
    if (TryInvoke(scrollbar, "SetScrollbarParams", total, visible, pos01)) return;
    if (TryInvoke(scrollbar, "SetValues", total, visible, pos01)) return;

    bool any = false;

    any |= TryInvoke(scrollbar, "SetHeights", total, visible);
    any |= TryInvoke(scrollbar, "SetNewTotalHeight", total, visible);
    any |= TryInvoke(scrollbar, "SetNewHeights", total, visible);

    any |= TryInvoke(scrollbar, "SetScrollbarPosition", pos01);
    any |= TryInvoke(scrollbar, "SetScrollPosition", pos01);
    any |= TryInvoke(scrollbar, "SetPosition", pos01);

    if (any) return;

    // Last resort: set common fields/properties via reflection.
    try
    {
        var t = scrollbar.GetType();
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        foreach (var pn in new[] { "TotalHeight", "totalHeight", "totalheight" })
        {
            var p = t.GetProperty(pn, flags);
            if (p != null && p.CanWrite)
            {
                try { p.SetValue(scrollbar, Convert.ChangeType(total, p.PropertyType)); } catch { }
            }

            var f = t.GetField(pn, flags);
            if (f != null)
            {
                try { f.SetValue(scrollbar, Convert.ChangeType(total, f.FieldType)); } catch { }
            }
        }

        foreach (var pn in new[] { "VisibleHeight", "visibleHeight", "visibleheight" })
        {
            var p = t.GetProperty(pn, flags);
            if (p != null && p.CanWrite)
            {
                try { p.SetValue(scrollbar, Convert.ChangeType(visible, p.PropertyType)); } catch { }
            }

            var f = t.GetField(pn, flags);
            if (f != null)
            {
                try { f.SetValue(scrollbar, Convert.ChangeType(visible, f.FieldType)); } catch { }
            }
        }

        foreach (var pn in new[] { "ScrollPosition", "scrollPosition", "scrollPos", "scrollpos" })
        {
            var p = t.GetProperty(pn, flags);
            if (p != null && p.CanWrite)
            {
                try { p.SetValue(scrollbar, Convert.ChangeType(pos01, p.PropertyType)); } catch { }
            }

            var f = t.GetField(pn, flags);
            if (f != null)
            {
                try { f.SetValue(scrollbar, Convert.ChangeType(pos01, f.FieldType)); } catch { }
            }
        }
    }
    catch
    {
        // ignore
    }
}


        
        object TryGetScrollbar(string key)
        {
            if (SingleComposer == null || key == null) return null;

            var t = SingleComposer.GetType();
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            // Prefer official composer methods if they exist (varies by VS version).
            foreach (var name in new[] { "GetScrollbar", "GetVerticalScrollbar" })
            {
                var m = t.GetMethod(name, flags, null, new[] { typeof(string) }, null);
                if (m != null)
                {
                    try { return m.Invoke(SingleComposer, new object[] { key }); }
                    catch { }
                }
            }

            // Some versions expose a generic GetElement(string)
            var m2 = t.GetMethod("GetElement", flags, null, new[] { typeof(string) }, null);
            if (m2 != null)
            {
                try { return m2.Invoke(SingleComposer, new object[] { key }); }
                catch { }
            }

            // Fallback: rummage for an internal elements dictionary.
            // This avoids relying on extension methods, which reflection won't see.
            try
            {
                foreach (var p in t.GetProperties(flags))
                {
                    if (!typeof(System.Collections.IDictionary).IsAssignableFrom(p.PropertyType)) continue;
                    var dict = p.GetValue(SingleComposer) as System.Collections.IDictionary;
                    if (dict == null) continue;
                    if (dict.Contains(key)) return dict[key];
                }

                foreach (var f in t.GetFields(flags))
                {
                    if (!typeof(System.Collections.IDictionary).IsAssignableFrom(f.FieldType)) continue;
                    var dict = f.GetValue(SingleComposer) as System.Collections.IDictionary;
                    if (dict == null) continue;
                    if (dict.Contains(key)) return dict[key];
                }
            }
            catch { }

            return null;
        }


        
        static bool TryInvoke(object target, string methodName, params object[] args)
        {
            if (target == null || methodName == null) return false;

            var t = target.GetType();
            int argc = args?.Length ?? 0;

            foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (!string.Equals(m.Name, methodName, StringComparison.Ordinal)) continue;

                var ps = m.GetParameters();
                if (ps.Length != argc) continue;

                // Try to coerce args into the method's expected parameter types.
                object[] coerced = new object[argc];
                bool ok = true;

                for (int i = 0; i < argc; i++)
                {
                    object a = args[i];
                    var pt = ps[i].ParameterType;

                    if (a == null)
                    {
                        if (pt.IsValueType && Nullable.GetUnderlyingType(pt) == null)
                        {
                            ok = false;
                            break;
                        }

                        coerced[i] = null;
                        continue;
                    }

                    if (pt.IsInstanceOfType(a))
                    {
                        coerced[i] = a;
                        continue;
                    }

                    try
                    {
                        // Handle enums (common in VS API)
                        if (pt.IsEnum)
                        {
                            coerced[i] = Enum.ToObject(pt, a);
                            continue;
                        }

                        // Handle numeric conversions (float -> double etc.)
                        if (a is IConvertible && typeof(IConvertible).IsAssignableFrom(pt))
                        {
                            coerced[i] = Convert.ChangeType(a, pt);
                            continue;
                        }
                    }
                    catch
                    {
                        ok = false;
                        break;
                    }

                    ok = false;
                    break;
                }

                if (!ok) continue;

                try
                {
                    m.Invoke(target, coerced);
                    return true;
                }
                catch { }
            }

            return false;
        }



        void ComposeMyView(int width, int height)
        {
            // Layout: search (top), selectable list (scrollable), dropdown (optional), info panel, buttons.
            var searchBounds = ElementBounds.Fixed(0, 60, width - 20, 30);

            var listBounds = ElementBounds.Fixed(0, 95, width - 60, 170);
            var scrollBounds = ElementBounds.Fixed(width - 50, 95, 30, 170);

            var dropdownBounds = ElementBounds.Fixed(0, 270, width - 20, 30);
            var infoBounds = ElementBounds.Fixed(0, 305, width - 20, 80);

            var btnRowY1 = 395.0;
            var btnW = (width - 40) / 3.0;

            var btnSpawn = ElementBounds.Fixed(0, btnRowY1, btnW, 30);
            var btnTeleport = ElementBounds.Fixed(btnW + 10, btnRowY1, btnW, 30);
            var btnUnclaim = ElementBounds.Fixed((btnW + 10) * 2, btnRowY1, btnW, 30);

            // Build dropdown (labels must never show any IDs)
            var dropdownData = BuildDropdownData(entries);
            int sel = Math.Max(0, Math.Min(mySelectedIndex, dropdownData.names.Length - 1));

            SingleComposer
                .AddTextInput(searchBounds, OnMySearchChanged, CairoFont.WhiteSmallText(), "eg-my-search")
                .AddRichtext(GetMyEntitiesListVtml(), CairoFont.WhiteSmallText(), listBounds, OnMyListLinkClicked, "eg-my-list")
                .AddVerticalScrollbar(OnMyScroll, scrollBounds, "eg-my-scroll")
                // Vintage Story's dropdown takes codes first, display values second.
                // If these are passed in the opposite order, the control will visibly show GUIDs.
                .AddDropDown(dropdownData.codes, dropdownData.names, sel, OnSelectionChanged, dropdownBounds, "eg-dropdown")
                .AddRichtext(GetInfoVtml(), CairoFont.WhiteSmallText(), infoBounds, "eg-my-info")
                // Buttons
                .AddButton("Spawn", OnSpawnClicked, btnSpawn, EnumButtonStyle.Normal, "eg-spawn")
                .AddButton("Teleport", OnTeleportClicked, btnTeleport, EnumButtonStyle.Normal, "eg-teleport")
                .AddButton("Unclaim", OnUnclaimClicked, btnUnclaim, EnumButtonStyle.Normal, "eg-unclaim");

            // Populate initial search text
        }

        string GetMyEntitiesListVtml()
        {
            var filtered = GetFiltered(entries, mySearchText);
            if (filtered.Count == 0)
            {
                if (entries == null || entries.Count == 0)
                {
                    return "<i>No claimed entities yet.<br/>Use the Entity Deed on an entity to claim it.</i>";
                }

                return "<i>No matches.</i>";
            }

            // Clamp paging against the filtered list.
            int maxStart = Math.Max(0, filtered.Count - GetMyPageSize());
            myStartIndex = Math.Max(0, Math.Min(myStartIndex, maxStart));

            string selectedGuid = entries != null && entries.Count > 0 && mySelectedIndex >= 0 && mySelectedIndex < entries.Count
                ? entries[mySelectedIndex].EgGuid
                : null;

            int start = myStartIndex;
            int end = Math.Min(filtered.Count, start + GetMyPageSize());

            var parts = new List<string>(GetMyPageSize());
            for (int i = start; i < end; i++)
            {
                var e = filtered[i];

                // Requirement: show only present/dead in the selection panel.
                bool isDead = e.MarkedDead || !e.IsPresent;
                string status = isDead
                    ? "<font color=\"#ff5a5a\">dead</font>"
                    : "<font color=\"#7CFC90\">present</font>";

                string name = Escape(GetEntryLabel(e));
                string species = Escape(GetEntityCodeLabel(e));
                string owner = Escape(GetOwnerLabel(e));

                string prefix = !string.IsNullOrEmpty(selectedGuid) && string.Equals(selectedGuid, e.EgGuid, StringComparison.Ordinal)
                    ? "<font color=\"#ffffa0\">▶ </font>"
                    : "";

                string href = "egsel:" + EscapeAttr(e.EgGuid ?? "");
                parts.Add($"{prefix}<a href=\"{href}\">{status}  <b>{name}</b> ({species}) - {owner}</a><br/>");
            }

            return string.Join("", parts);
        }

        
void OnMyScroll(float scrollPos)
{
    if (isSettingUpDialog) return;
    if (suppressMyScrollCallback) return;

    // VS sometimes reports scrollbar position normalized [0..1], and sometimes as absolute scroll units [0..max].
    // Support both so the scrollbar works across versions.
    int visible = GetMyPageSize();
    int total = GetFiltered(entries, mySearchText)?.Count ?? 0;
    int maxStart = Math.Max(0, total - visible);

    float pos01 = scrollPos;
    if (maxStart > 0 && scrollPos > 1.0001f)
    {
        // treat as absolute units
        pos01 = scrollPos / (float)maxStart;
    }

    pos01 = Clamp01(pos01);

    myScrollPos = pos01;

    int start = maxStart <= 0 ? 0 : (int)Math.Round(pos01 * maxStart);
    start = Math.Max(0, Math.Min(start, maxStart));

    myStartIndex = start;

    if (IsOpened()) SetupDialog();
}


        void ComposeAdminView(int width, int height)
        {
            // Admin UI: do NOT pre-load the entire list.
            // Layout: user dropdown, species dropdown, search, list (scrollable), selection dropdown, info panel, buttons.

            var userDdBounds = ElementBounds.Fixed(0, 60, width - 20, 30);
            var speciesDdBounds = ElementBounds.Fixed(0, 95, width - 20, 30);
            var searchBounds = ElementBounds.Fixed(0, 130, width - 20, 30);

            var listBounds = ElementBounds.Fixed(0, 165, width - 60, 160);
            var scrollBounds = ElementBounds.Fixed(width - 50, 165, 30, 160);

            var selectBounds = ElementBounds.Fixed(0, 330, width - 20, 30);
            var infoBounds = ElementBounds.Fixed(0, 365, width - 20, 70);

            var btnRowY1 = 440.0;
            var btnRowY2 = 480.0;
            var btnW = (width - 40) / 3.0;

            var btnSpawnSaved = ElementBounds.Fixed(0, btnRowY1, btnW, 30);
            var btnSpawnHere = ElementBounds.Fixed(btnW + 10, btnRowY1, btnW, 30);
            var btnForceUnclaim = ElementBounds.Fixed((btnW + 10) * 2, btnRowY1, btnW, 30);

            var btnTeleportSaved = ElementBounds.Fixed(0, btnRowY2, btnW, 30);
            var btnTeleportHere = ElementBounds.Fixed(btnW + 10, btnRowY2, btnW, 30);

            // Build user dropdown (codes = UIDs, names = player names)
            var (userNames, userCodes) = BuildAdminUserDropdownData();
            int userSelIndex = IndexOfCode(userCodes, adminOwnerUidFilter);

            // Build species dropdown (codes = entity codes)
            var (specNames, specCodes) = BuildAdminSpeciesDropdownData();
            int specSelIndex = IndexOfCode(specCodes, adminSpeciesFilter);

            // Build per-entry selection dropdown (only from currently loaded list)
            var dropdownData = BuildAdminDropdownData(adminEntries);
            int entrySel = Math.Max(0, Math.Min(adminSelectedIndex, dropdownData.names.Length - 1));

            SingleComposer
                .AddDropDown(userCodes, userNames, userSelIndex, OnAdminUserSelected, userDdBounds, "eg-admin-user-dd")
                .AddDropDown(specCodes, specNames, specSelIndex, OnAdminSpeciesSelected, speciesDdBounds, "eg-admin-species-dd")
                .AddTextInput(searchBounds, OnAdminSearchChanged, CairoFont.WhiteSmallText(), "eg-admin-search")
                .AddRichtext(GetAdminListVtml(), CairoFont.WhiteSmallText(), listBounds, OnAdminListLinkClicked, "eg-admin-list")
                .AddVerticalScrollbar(OnAdminScroll, scrollBounds, "eg-admin-scroll")
                .AddDropDown(dropdownData.codes, dropdownData.names, entrySel, OnAdminSelectionChanged, selectBounds, "eg-admin-dropdown")
                .AddRichtext(GetAdminInfoVtml(), CairoFont.WhiteSmallText(), infoBounds, "eg-admin-info")
                .AddButton("Spawn (saved)", OnAdminSpawnClicked, btnSpawnSaved, EnumButtonStyle.Normal, "eg-admin-spawn")
                .AddButton("Spawn here", OnAdminSpawnHereClicked, btnSpawnHere, EnumButtonStyle.Normal, "eg-admin-spawn-here")
                .AddButton("Force Unclaim", OnAdminUnclaimClicked, btnForceUnclaim, EnumButtonStyle.Normal, "eg-admin-unclaim")
                .AddButton("Teleport (saved)", OnAdminTeleportClicked, btnTeleportSaved, EnumButtonStyle.Normal, "eg-admin-teleport")
                .AddButton("Teleport here", OnAdminTeleportHereClicked, btnTeleportHere, EnumButtonStyle.Normal, "eg-admin-teleport-here");
        }

        /// <summary>
        /// Builds dropdown data ensuring labels are user-friendly and unique.
        /// Returns parallel arrays: display names and internal codes (GUIDs).
        /// </summary>
        (string[] names, string[] codes) BuildDropdownData(List<EgEntry> entryList)
        {
            if (entryList == null || entryList.Count == 0)
            {
                return (new[] { "(none)" }, new[] { "none" });
            }

            // Requirement: dropdowns must never show any IDs, coordinates, or GUIDs.
            // Only show: Name, Species, Owner.
            var rawLabels = entryList.Select(e =>
            {
                string name = GetEntryLabel(e);
                string species = GetEntityCodeLabel(e);
                string owner = GetOwnerLabel(e);
                return $"{name} ({species}) - {owner}";
            }).ToList();

            var uniqueLabels = MakeUniqueLabels(rawLabels);
            var codes = entryList.Select(e => e.EgGuid ?? "").ToArray();

            return (uniqueLabels, codes);
        }

        /// <summary>
        /// Builds admin dropdown data with owner information included.
        /// </summary>
        (string[] names, string[] codes) BuildAdminDropdownData(List<EgEntry> entryList)
        {
            if (entryList == null || entryList.Count == 0)
            {
                return (new[] { "(none)" }, new[] { "none" });
            }

            // Requirement: dropdowns must never show any IDs. Only: Name, Species, Owner.
            var rawLabels = entryList.Select(e =>
            {
                string name = GetEntryLabel(e);
                string species = GetEntityCodeLabel(e);
                string owner = GetOwnerLabel(e);
                return $"{name} ({species}) - {owner}";
            }).ToList();

            var uniqueLabels = MakeUniqueLabels(rawLabels);
            var codes = entryList.Select(e => e.EgGuid ?? "").ToArray();

            return (uniqueLabels, codes);
        }

        (string[] names, string[] codes) BuildAdminUserDropdownData()
        {
            // Codes are UIDs, display names are user-facing.
            var names = new List<string> { "(no user selected)" };
            var codes = new List<string> { "" };

            if (adminOwners != null)
            {
                foreach (var o in adminOwners)
                {
                    if (o == null) continue;
                    string nm = string.IsNullOrWhiteSpace(o.OwnerName) ? (o.OwnerUid ?? "(unknown)") : o.OwnerName;
                    int ct = Math.Max(0, o.ClaimCount);
                    names.Add($"{nm} ({ct})");
                    codes.Add(o.OwnerUid ?? "");
                }
            }

            return (names.ToArray(), codes.ToArray());
        }

        (string[] names, string[] codes) BuildAdminSpeciesDropdownData()
        {
            // If a user is selected AND we have loaded that user's list, show only species they own.
            IEnumerable<string> species = null;

            if (!string.IsNullOrWhiteSpace(adminOwnerUidFilter) && adminEntries != null && adminEntries.Count > 0)
            {
                species = adminEntries
                    .Where(e => e != null && !string.IsNullOrWhiteSpace(e.EntityCode))
                    .Select(e => e.EntityCode)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                species = (adminAllSpecies ?? new List<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
            }

            var names = new List<string> { "(all species)" };
            var codes = new List<string> { "" };

            foreach (var sp in species)
            {
                names.Add(sp);
                codes.Add(sp);
            }

            return (names.ToArray(), codes.ToArray());
        }

        static int IndexOfCode(string[] codes, string code)
        {
            if (codes == null || codes.Length == 0) return 0;
            if (string.IsNullOrEmpty(code)) return 0;

            for (int i = 0; i < codes.Length; i++)
            {
                if (string.Equals(codes[i] ?? "", code, StringComparison.OrdinalIgnoreCase)) return i;
            }

            return 0;
        }

        bool AdminHasAnyFilterActive()
        {
            return !string.IsNullOrWhiteSpace(adminOwnerUidFilter) ||
                   !string.IsNullOrWhiteSpace(adminSpeciesFilter) ||
                   !string.IsNullOrWhiteSpace(adminSearchText);
        }

        List<EgEntry> GetAdminFilteredList()
        {
            // No filter selected and nothing loaded -> show blank list (by design).
            if (!AdminHasAnyFilterActive() && (adminEntries == null || adminEntries.Count == 0))
            {
                return new List<EgEntry>();
            }

            var filtered = GetFiltered(adminEntries, adminSearchText);

            if (!string.IsNullOrWhiteSpace(adminSpeciesFilter))
            {
                filtered = filtered
                    .Where(e => e != null && string.Equals(e.EntityCode ?? "", adminSpeciesFilter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            return filtered;
        }

        string GetAdminTitleVtml()
        {
            var filtered = GetAdminFilteredList();
            int totalLoaded = adminEntries?.Count ?? 0;

            if (totalLoaded == 0 && !AdminHasAnyFilterActive())
            {
                return "<b>Claimed entities (admin)</b>";
            }

            if (totalLoaded == 0 && AdminHasAnyFilterActive())
            {
                return "<b>Claimed entities (admin) · loading...</b>";
            }

            int start = Math.Max(0, Math.Min(adminStartIndex, GetAdminMaxStart()));
            int count = GetAdminPageSize();
            int end = Math.Min(filtered.Count, start + count);

            string suffix = "";
            if (!string.IsNullOrWhiteSpace(adminOwnerUidFilter)) suffix += " · user filter";
            if (!string.IsNullOrWhiteSpace(adminSpeciesFilter)) suffix += " · species filter";
            if (!string.IsNullOrWhiteSpace(adminSearchText)) suffix += " · search";

            return $"<b>Claimed entities (admin) · {start + 1}-{end} of {filtered.Count}{suffix}</b>";
        }
        string GetAdminListVtml()
        {
            // Blank state: do not pre-load anything.
            if (!AdminHasAnyFilterActive() && (adminEntries == null || adminEntries.Count == 0))
            {
                return "<i>Select a user, select a species, or type in the search box to load entities.</i>";
            }

            // If filters are active but nothing is loaded yet, we're waiting on the server.
            if (AdminHasAnyFilterActive() && (adminEntries == null || adminEntries.Count == 0))
            {
                return "<i>Loading...</i>";
            }

            var filtered = GetAdminFilteredList();

            if (filtered.Count == 0)
            {
                return "<i>No matches.</i>";
            }

            // Clamp paging against the filtered list.
            int maxStart = Math.Max(0, filtered.Count - GetAdminPageSize());
            adminStartIndex = Math.Max(0, Math.Min(adminStartIndex, maxStart));

            string selectedGuid = adminEntries != null && adminEntries.Count > 0 && adminSelectedIndex >= 0 && adminSelectedIndex < adminEntries.Count
                ? adminEntries[adminSelectedIndex].EgGuid
                : null;

            int start = adminStartIndex;
            int end = Math.Min(filtered.Count, start + GetAdminPageSize());

            var parts = new List<string>(GetAdminPageSize());
            for (int i = start; i < end; i++)
            {
                var e = filtered[i];
                if (e == null) continue;

                // Requirement: show only present/dead in the selection panel.
                bool isDead = e.MarkedDead || !e.IsPresent;
                string status = isDead
                    ? "<font color=\"#ff5a5a\">dead</font>"
                    : "<font color=\"#7CFC90\">present</font>";

                string name = Escape(GetEntryLabel(e));
                string species = Escape(GetEntityCodeLabel(e));
                string owner = Escape(GetOwnerLabel(e));

                string prefix = !string.IsNullOrEmpty(selectedGuid) && string.Equals(selectedGuid, e.EgGuid, StringComparison.Ordinal)
                    ? "<font color=\"#ffffa0\">▶ </font>"
                    : "";

                string href = "egseladmin:" + EscapeAttr(e.EgGuid ?? "");
                parts.Add($"{prefix}<a href=\"{href}\">{status}  <b>{name}</b> ({species}) - {owner}</a><br/>");
            }

            return string.Join("", parts);
        }



        string GetAdminInfoVtml()
        {
            if (adminEntries == null || adminEntries.Count == 0 || adminSelectedIndex < 0 || adminSelectedIndex >= adminEntries.Count)
                return "<i>No entity selected.</i>";

            var e = adminEntries[adminSelectedIndex];

            // Admin panel: keep this compact so it never bleeds past the info box.
            // The most important info is what the player typed when claiming.
            string owner = Escape(GetOwnerLabel(e));
            string name = Escape(GetEntryLabel(e));

            // First line: what you asked for, e.g. "Pandy (PureWinter)"
            var sb = new System.Text.StringBuilder();
            sb.Append($"<b>{name}</b> ({owner})");

            // Second line: optional appearance/wearing (trimmed to avoid overflow)
            bool hasAppearance = !string.IsNullOrWhiteSpace(e.NoteAppearance);
            bool hasWearing = !string.IsNullOrWhiteSpace(e.NoteWearing);

            if (hasAppearance || hasWearing)
            {
                sb.Append("<br/>");
                if (hasAppearance)
                {
                    sb.Append($"<b>Appearance:</b> {Escape(Truncate(e.NoteAppearance.Trim(), 60))}");
                }
                if (hasWearing)
                {
                    if (hasAppearance) sb.Append("  ");
                    sb.Append($"<b>Wearing:</b> {Escape(Truncate(e.NoteWearing.Trim(), 60))}");
                }
            }

            return sb.ToString();
        }
        int GetAdminPageSize()
        {
            return AdminPageSizeConst;
        }

        int GetMyPageSize()
        {
            return MyPageSizeConst;
        }

        int GetMyMaxStart()
        {
            var filtered = GetFiltered(entries, mySearchText);
            return Math.Max(0, filtered.Count - GetMyPageSize());
        }

        int GetAdminMaxStart()
        {
            var filtered = GetAdminFilteredList();
            return Math.Max(0, filtered.Count - GetAdminPageSize());
        }

        
void OnAdminScroll(float scrollPos)
{
    if (isSettingUpDialog) return;
    if (suppressAdminScrollCallback) return;

    // VS sometimes reports scrollbar position normalized [0..1], and sometimes as absolute scroll units [0..max].
    // Support both so the scrollbar works across versions.
    int visible = GetAdminPageSize();
    int total = GetAdminFilteredList()?.Count ?? 0;
    int maxStart = Math.Max(0, total - visible);

    float pos01 = scrollPos;
    if (maxStart > 0 && scrollPos > 1.0001f)
    {
        // treat as absolute units
        pos01 = scrollPos / (float)maxStart;
    }

    pos01 = Clamp01(pos01);

    adminScrollPos = pos01;

    int start = maxStart <= 0 ? 0 : (int)Math.Round(pos01 * maxStart);
    start = Math.Max(0, Math.Min(start, maxStart));

    adminStartIndex = start;

    if (IsOpened()) SetupDialog();
}


        void OnTitleBarCloseClicked()
        {
            TryClose();
        }

        void OnSelectionChanged(string code, bool selected)
        {
            if (!selected) return;
            if (entries == null || entries.Count == 0) return;

            int idx = entries.FindIndex(e => e.EgGuid == code);
            if (idx >= 0) mySelectedIndex = idx;

            statusLine = "Selected.";
            if (IsOpened()) SetupDialog();
        }

        void OnAdminSelectionChanged(string code, bool selected)
        {
            if (!selected) return;
            if (adminEntries == null || adminEntries.Count == 0) return;

            int idx = adminEntries.FindIndex(e => e.EgGuid == code);
            if (idx >= 0) adminSelectedIndex = idx;

            statusLine = "Admin selected.";
            if (IsOpened()) SetupDialog();
        }

        void OnAdminUserSelected(string code, bool selected)
        {
            if (!selected) return;

            adminOwnerUidFilter = code ?? "";
            adminSpeciesFilter = ""; // reset species when changing user

            adminSearchText = adminSearchText ?? "";
            adminStartIndex = 0;
            adminScrollPos = 0f;
            adminSelectedIndex = 0;

            // Clear current list until we load (or decide to stay blank).
            adminEntries = new List<EgEntry>();

            if (!string.IsNullOrWhiteSpace(adminOwnerUidFilter))
            {
                // Load that user's claimed entities.
                pendingAdminLoadKind = AdminLoadKind.OwnerList;
                statusLine = "Loading user claims...";
                SafeSend(new EgAdminQueryRequest { OwnerUid = adminOwnerUidFilter, EntityCode = "" });
            }
            else
            {
                // No user selected: show blank until species/search triggers a load.
                statusLine = "Admin list: pick a user/species or type to search.";
            }

            if (IsOpened()) SetupDialog();
        }

        void OnAdminSpeciesSelected(string code, bool selected)
        {
            if (!selected) return;

            adminSpeciesFilter = code ?? "";

            adminStartIndex = 0;
            adminScrollPos = 0f;
            adminSelectedIndex = 0;

            // If a user is selected, species is a local filter over that user's already-loaded list.
            if (!string.IsNullOrWhiteSpace(adminOwnerUidFilter))
            {
                if (IsOpened()) SetupDialog();
                return;
            }

            // No user selected: selecting a species should load that species across all owners.
            if (string.IsNullOrWhiteSpace(adminSpeciesFilter))
            {
                // Species cleared. If we have an all-cache (from search), show nothing unless search is active.
                if (string.IsNullOrWhiteSpace(adminSearchText))
                {
                    adminEntries = new List<EgEntry>();
                    statusLine = "Admin list: pick a user/species or type to search.";
                }

                if (IsOpened()) SetupDialog();
                return;
            }

            // If we already have a cached full list, don't hit the server again.
            if (adminAllEntriesCache != null && adminAllEntriesCache.Count > 0)
            {
                adminEntries = adminAllEntriesCache;
                statusLine = $"Loaded cached admin list ({adminAllEntriesCache.Count}).";
                if (IsOpened()) SetupDialog();
                return;
            }

            // Otherwise, query the server by species.
            adminEntries = new List<EgEntry>();
            pendingAdminLoadKind = AdminLoadKind.SpeciesList;
            statusLine = "Loading species list...";
            SafeSend(new EgAdminQueryRequest { OwnerUid = "", EntityCode = adminSpeciesFilter });

            if (IsOpened()) SetupDialog();
        }


        void OnMySearchChanged(string text)
        {
            mySearchText = text ?? "";
            myStartIndex = 0;
            myScrollPos = 0f;
            if (IsOpened()) SetupDialog();
        }

        void OnAdminSearchChanged(string text)
        {
            adminSearchText = text ?? "";
            adminStartIndex = 0;
            adminScrollPos = 0f;
            adminSelectedIndex = 0;

            bool ownerSelected = !string.IsNullOrWhiteSpace(adminOwnerUidFilter);
            bool speciesSelected = !string.IsNullOrWhiteSpace(adminSpeciesFilter);
            bool searchActive = !string.IsNullOrWhiteSpace(adminSearchText);

            // If no user is loaded: typing into search loads the entire list once, then filters locally.
            if (!ownerSelected && !speciesSelected)
            {
                if (searchActive)
                {
                    if (adminAllEntriesCache == null)
                    {
                        // Avoid spamming: only send if we don't already have a full-list request in flight.
                        if (pendingAdminLoadKind != AdminLoadKind.FullAll)
                        {
                            pendingAdminLoadKind = AdminLoadKind.FullAll;
                            statusLine = "Loading admin list for search...";
                            SafeSend(new EgAdminListRequest());
                        }
                    }
                    else
                    {
                        adminEntries = adminAllEntriesCache;
                    }
                }
                else
                {
                    // No user/species/search: show blank list.
                    adminEntries = new List<EgEntry>();
                    statusLine = "Admin list: pick a user/species or type to search.";
                }

                if (IsOpened()) SetupDialog();
                return;
            }

            // If a user is loaded, search just filters that user's loaded list.
            // If only a species is loaded (no user), search filters whatever we loaded for that species.
            if (IsOpened()) SetupDialog();
        }

        void OnMyListLinkClicked(LinkTextComponent link)
        {
            string href = link?.Href ?? "";
            if (!href.StartsWith("egsel:", StringComparison.Ordinal)) return;

            string guid = href.Substring("egsel:".Length);
            int idx = entries?.FindIndex(e => e.EgGuid == guid) ?? -1;
            if (idx >= 0) mySelectedIndex = idx;
            if (IsOpened()) SetupDialog();
        }

        void OnAdminListLinkClicked(LinkTextComponent link)
        {
            string href = link?.Href ?? "";
            if (!href.StartsWith("egseladmin:", StringComparison.Ordinal)) return;

            string guid = href.Substring("egseladmin:".Length);
            int idx = adminEntries?.FindIndex(e => e.EgGuid == guid) ?? -1;
            if (idx >= 0) adminSelectedIndex = idx;
            if (IsOpened()) SetupDialog();
        }

        bool OnSpawnClicked()
        {
            if (entries == null || entries.Count == 0) { statusLine = "Nothing to spawn."; if (IsOpened()) SetupDialog(); return true; }

            var e = entries[Math.Max(0, Math.Min(mySelectedIndex, entries.Count - 1))];
            SafeSend(new EgSpawnRequest { EgGuid = e.EgGuid });
            statusLine = "Spawn requested...";
            if (IsOpened()) SetupDialog();
            return true;
        }

        bool OnTeleportClicked()
        {
            if (entries == null || entries.Count == 0) { statusLine = "Nothing to teleport."; if (IsOpened()) SetupDialog(); return true; }

            var e = entries[Math.Max(0, Math.Min(mySelectedIndex, entries.Count - 1))];
            SafeSend(new EgTeleportRequest { EgGuid = e.EgGuid });
            statusLine = "Teleport requested...";
            if (IsOpened()) SetupDialog();
            return true;
        }

        bool OnUnclaimClicked()
        {
            if (entries == null || entries.Count == 0) { statusLine = "Nothing to unclaim."; if (IsOpened()) SetupDialog(); return true; }

            var e = entries[Math.Max(0, Math.Min(mySelectedIndex, entries.Count - 1))];
            SafeSend(new EgUnclaimRequest { EgGuid = e.EgGuid });
            statusLine = "Unclaim requested...";
            if (IsOpened()) SetupDialog();
            return true;
        }

        bool OnAdminSpawnClicked()
        {
            if (adminEntries == null || adminEntries.Count == 0) { statusLine = "Admin: nothing to spawn."; if (IsOpened()) SetupDialog(); return true; }

            var e = adminEntries[Math.Max(0, Math.Min(adminSelectedIndex, adminEntries.Count - 1))];
            SafeSend(new EgAdminSpawnRequest { EgGuid = e.EgGuid });
            statusLine = "Admin spawn requested...";
            if (IsOpened()) SetupDialog();
            return true;
        }

        bool OnAdminSpawnHereClicked()
        {
            if (adminEntries == null || adminEntries.Count == 0) { statusLine = "Nothing to spawn."; if (IsOpened()) SetupDialog(); return true; }

            var e = adminEntries[Math.Max(0, Math.Min(adminSelectedIndex, adminEntries.Count - 1))];
            SafeSend(new EgAdminSpawnRequest { EgGuid = e.EgGuid, ToAdmin = true });
            statusLine = "Admin spawn here requested...";
            if (IsOpened()) SetupDialog();
            return true;
        }

        bool OnAdminTeleportHereClicked()
        {
            if (adminEntries == null || adminEntries.Count == 0) { statusLine = "Nothing to teleport."; if (IsOpened()) SetupDialog(); return true; }

            var e = adminEntries[Math.Max(0, Math.Min(adminSelectedIndex, adminEntries.Count - 1))];
            SafeSend(new EgAdminTeleportRequest { EgGuid = e.EgGuid, ToAdmin = true });
            statusLine = "Admin teleport here requested...";
            if (IsOpened()) SetupDialog();
            return true;
        }

        bool OnAdminTeleportClicked()
        {
            if (adminEntries == null || adminEntries.Count == 0) { statusLine = "Admin: nothing to teleport."; if (IsOpened()) SetupDialog(); return true; }

            var e = adminEntries[Math.Max(0, Math.Min(adminSelectedIndex, adminEntries.Count - 1))];
            SafeSend(new EgAdminTeleportRequest { EgGuid = e.EgGuid });
            statusLine = "Admin teleport requested...";
            if (IsOpened()) SetupDialog();
            return true;
        }

        bool OnAdminUnclaimClicked()
        {
            if (adminEntries == null || adminEntries.Count == 0) { statusLine = "Admin: nothing to unclaim."; if (IsOpened()) SetupDialog(); return true; }

            var e = adminEntries[Math.Max(0, Math.Min(adminSelectedIndex, adminEntries.Count - 1))];
            SafeSend(new EgAdminUnclaimRequest { EgGuid = e.EgGuid });
            statusLine = "Force unclaim requested...";
            if (IsOpened()) SetupDialog();
            return true;
        }

        bool OnRefreshClicked()
        {
            RequestRefresh();
            return true;
        }


        string GetInfoVtml()
        {
            if (entries == null || entries.Count == 0) return "<i>No entity selected.</i>";

            var e = entries[Math.Max(0, Math.Min(mySelectedIndex, entries.Count - 1))];

            string ownerRaw = GetOwnerLabel(e);
            if (string.IsNullOrWhiteSpace(ownerRaw) || ownerRaw == "(unknown)")
            {
                ownerRaw = capi?.World?.Player?.PlayerName ?? "Unknown";
            }

            string owner = Escape(ownerRaw);
            string name = Escape(GetEntryLabel(e));

            string status = e.MarkedDead
                ? "<font color=\"#ff5a5a\">dead</font>"
                : e.IsPresent ? "<font color=\"#7CFC90\">present</font>" : "<font color=\"#b0b0b0\">missing</font>";

            var sb = new System.Text.StringBuilder();
            sb.Append($"<b>{name}</b> ({owner})");
            sb.Append($"<br/>Status: {status}");

            bool hasAppearance = !string.IsNullOrWhiteSpace(e.NoteAppearance);
            bool hasWearing = !string.IsNullOrWhiteSpace(e.NoteWearing);

            if (hasAppearance)
            {
                sb.Append($"<br/><b>Appearance:</b> {Escape(Truncate(e.NoteAppearance.Trim(), 60))}");
            }

            if (hasWearing)
            {
                sb.Append($"<br/><b>Wearing:</b> {Escape(Truncate(e.NoteWearing.Trim(), 60))}");
            }

            return sb.ToString();
        }

        string GetStatusVtml()
        {
            return $"<i>{Escape(statusLine)}</i>";
        }

        /// <summary>
        /// Gets the display label for an entry. NEVER returns a GUID.
        /// Priority: custom name > entity display name > entity code > fallback text.
        /// </summary>
        static string GetEntryLabel(EgEntry e)
        {
            if (e == null) return "(unknown)";

            // 1. Use player-entered custom name if available (highest priority)
            string noteName = e.NoteName?.Trim();
            if (!string.IsNullOrWhiteSpace(noteName)) return noteName;

            // 2. Use entity's display name if available
            string displayName = e.DisplayName?.Trim();
            if (!string.IsNullOrWhiteSpace(displayName)) return displayName;

            // 3. Use entity code as a readable fallback (strip namespace)
            string entityCode = e.EntityCode?.Trim();
            if (!string.IsNullOrWhiteSpace(entityCode))
            {
                // Convert "game:pig-male" to "pig-male"
                int colonIndex = entityCode.LastIndexOf(':');
                if (colonIndex >= 0 && colonIndex < entityCode.Length - 1)
                {
                    return entityCode.Substring(colonIndex + 1);
                }
                return entityCode;
            }

            // 4. Final fallback
            return "(unnamed entity)";
        }

        /// <summary>
        /// Gets the entity species/code label for display.
        /// </summary>
        static string GetEntityCodeLabel(EgEntry e)
        {
            if (e == null) return "?";

            string entityCode = e.EntityCode?.Trim();
            if (!string.IsNullOrWhiteSpace(entityCode))
            {
                // Convert "game:pig-male" to "pig"
                int colonIndex = entityCode.LastIndexOf(':');
                if (colonIndex >= 0 && colonIndex < entityCode.Length - 1)
                {
                    string afterColon = entityCode.Substring(colonIndex + 1);
                    // Remove gender suffix if present
                    if (afterColon.EndsWith("-male") || afterColon.EndsWith("-female"))
                    {
                        return afterColon.Substring(0, afterColon.LastIndexOf('-'));
                    }
                    return afterColon;
                }
                return entityCode;
            }

            return "?";
        }

        /// <summary>
        /// Gets the owner label for an entry (for admin view).
        /// </summary>
        static string GetOwnerLabel(EgEntry e)
        {
            if (e == null) return "?";

            string ownerName = e.OwnerName?.Trim();
            if (!string.IsNullOrWhiteSpace(ownerName)) return ownerName;

            string ownerUid = e.OwnerUid?.Trim();
            if (!string.IsNullOrWhiteSpace(ownerUid)) return ownerUid;

            return "?";
        }

        /// <summary>
        /// Makes labels unique by appending numbers to duplicates.
        /// </summary>
        static string[] MakeUniqueLabels(IEnumerable<string> rawLabels)
        {
            var list = rawLabels?.Select(s => string.IsNullOrWhiteSpace(s) ? "(unknown)" : s.Trim()).ToList()
                       ?? new List<string>();

            if (list.Count == 0) return new string[0];

            // Count occurrences
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in list)
            {
                counts[s] = counts.TryGetValue(s, out var c) ? c + 1 : 1;
            }

            // Append numbers to duplicates
            var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var result = new string[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                var baseLabel = list[i];
                if (counts[baseLabel] > 1)
                {
                    used.TryGetValue(baseLabel, out var u);
                    u++;
                    used[baseLabel] = u;
                    result[i] = $"{baseLabel} ({u})";
                }
                else
                {
                    result[i] = baseLabel;
                }
            }

            return result;
        }

        /// <summary>
        /// Filters a list by the given search text. Matches against entity name, species and owner.
        /// </summary>
        static List<EgEntry> GetFiltered(List<EgEntry> list, string searchText)
        {
            if (list == null || list.Count == 0) return new List<EgEntry>();

            if (string.IsNullOrWhiteSpace(searchText))
            {
                // Preserve ordering.
                return list.ToList();
            }

            string q = searchText.Trim();
            var filtered = new List<EgEntry>();

            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e == null) continue;

                // Requirement: search by entity name or player name (owner).
                string hay =
                    (GetEntryLabel(e) ?? "") + " " +
                    (e.DisplayName ?? "") + " " +
                    (GetEntityCodeLabel(e) ?? "") + " " +
                    (GetOwnerLabel(e) ?? "") + " " +
                    (e.OwnerUid ?? "");

                if (hay.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    filtered.Add(e);
                }
            }

            return filtered;
        }

        static string EscapeAttr(string s)
        {
            // Escape for inclusion in attribute values, e.g. href="...".
            return Escape(s).Replace("\"", "&quot;").Replace("'", "&#39;");
        }

        static string GetNotesVtml(EgEntry e)
        {
            if (e == null) return "";

            bool hasAny =
                !string.IsNullOrWhiteSpace(e.NoteName) ||
                !string.IsNullOrWhiteSpace(e.NoteAppearance) ||
                !string.IsNullOrWhiteSpace(e.NoteWearing);

            if (!hasAny) return "";

            string vtml = "<br/><b>Info</b><br/>";
            if (!string.IsNullOrWhiteSpace(e.NoteName)) vtml += $"Name: {Escape(Truncate(e.NoteName, 40))}<br/>";
            if (!string.IsNullOrWhiteSpace(e.NoteAppearance)) vtml += $"Appearance: {Escape(Truncate(e.NoteAppearance, 40))}<br/>";
            if (!string.IsNullOrWhiteSpace(e.NoteWearing)) vtml += $"Wearing: {Escape(Truncate(e.NoteWearing, 40))}<br/>";
            return vtml;
        }

        static string Truncate(string s, int maxLength)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= maxLength) return s;
            return s.Substring(0, maxLength - 3) + "...";
        }

        static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }

        public override void OnKeyDown(KeyEvent args)
        {
            // Let the base/composer handle the event first.
            base.OnKeyDown(args);
            if (args == null) return;

            // When typing in our search boxes, swallow the key event so the game doesn't trigger hotkeys.
            // (Vintage Story API moved focus helpers between versions; we use reflection to stay compatible.)
            if (IsSearchBoxFocused())
            {
                args.Handled = true;
            }
        }

        bool IsSearchBoxFocused()
        {
            if (SingleComposer == null) return false;

            // Check focus directly on the text inputs (property names vary by VS version).
            try
            {
                var my = SingleComposer.GetTextInput("eg-my-search");
                if (HasFocus(my)) return true;

                var ad = SingleComposer.GetTextInput("eg-admin-search");
                if (HasFocus(ad)) return true;
            }
            catch
            {
                // Defensive: if API differs, just don't block keys rather than crashing.
            }

            return false;
        }

        static bool HasFocus(object guiElement)
        {
            if (guiElement == null) return false;

            var t = guiElement.GetType();
            // Common property names seen across VS versions
            string[] props = { "HasFocus", "Focused", "IsFocused", "HasKeyboardFocus" };

            foreach (var name in props)
            {
                var p = t.GetProperty(name);
                if (p != null && p.PropertyType == typeof(bool))
                {
                    try
                    {
                        return (bool)p.GetValue(guiElement, null);
                    }
                    catch { }
                }
            }

            return false;
        }
    }
}