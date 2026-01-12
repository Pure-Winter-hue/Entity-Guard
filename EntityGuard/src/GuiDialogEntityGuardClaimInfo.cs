using System;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace EntityGuard.src
{
    public class GuiDialogEntityGuardClaimInfo : GuiDialog
    {
        public override string ToggleKeyCombinationCode => null;

        readonly IClientNetworkChannel channel;

        EgClaimInfoOpen data;

        const int MaxChars = 100;

        public GuiDialogEntityGuardClaimInfo(ICoreClientAPI capi, IClientNetworkChannel channel) : base(capi)
        {
            this.channel = channel;
        }

        public void SetData(EgClaimInfoOpen packet)
        {
            data = packet;
            if (IsOpened()) SetupDialog();
        }

        public override void OnGuiOpened()
        {
            base.OnGuiOpened();
            SetupDialog();
        }

        void SetupDialog()
        {
            int width = 520;
            int height = 220;

            var dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);

            var bgBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
            bgBounds.BothSizing = ElementSizing.FitToChildren;

            var innerBounds = ElementBounds.Fixed(0, GuiStyle.TitleBarHeight, width, height);
            bgBounds.WithChildren(innerBounds);

            double pad = 10;

            var claimedBounds = ElementBounds.Fixed(pad, pad, width - 2 * pad, 20);

            double labelW = 115;
            double inputW = width - 2 * pad - labelW;

            var row1Y = 40.0;
            var rowH = 30.0;
            var rowGap = 5.0;

            var lblName = ElementBounds.Fixed(pad, row1Y, labelW, rowH);
            var inpName = ElementBounds.Fixed(pad + labelW, row1Y, inputW, rowH);

            var row2Y = row1Y + rowH + rowGap;
            var lblAppearance = ElementBounds.Fixed(pad, row2Y, labelW, rowH);
            var inpAppearance = ElementBounds.Fixed(pad + labelW, row2Y, inputW, rowH);

            var row3Y = row2Y + rowH + rowGap;
            var lblWearing = ElementBounds.Fixed(pad, row3Y, labelW, rowH);
            var inpWearing = ElementBounds.Fixed(pad + labelW, row3Y, inputW, rowH);

            var hintY = row3Y + rowH + 6;
            var hintBounds = ElementBounds.Fixed(pad, hintY, width - 2 * pad, 20);

            var btnY = height - pad - 30;
            var btnW = (width - 2 * pad - 10) / 2.0;
            var btnSave = ElementBounds.Fixed(pad, btnY, btnW, 30);
            var btnCancel = ElementBounds.Fixed(pad + btnW + 10, btnY, btnW, 30);

            SingleComposer = capi.Gui.CreateCompo("entityguard-claiminfo", dialogBounds)
                .AddShadedDialogBG(bgBounds)
                .AddDialogTitleBar(Lang.Get("entityguard:gui-entityinfo-title"), OnTitleBarCloseClicked)
                .BeginChildElements(innerBounds)

                    .AddStaticText(Lang.Get("entityguard:gui-entityinfo-claimed", data?.DisplayName ?? ""), CairoFont.WhiteSmallText(), claimedBounds)

                    .AddStaticText(Lang.Get("entityguard:gui-entityinfo-name"), CairoFont.WhiteSmallText(), lblName)
                    .AddTextInput(inpName, OnNameChanged, CairoFont.WhiteSmallText(), "eg-claiminfo-name")

                    .AddStaticText(Lang.Get("entityguard:gui-entityinfo-appearance"), CairoFont.WhiteSmallText(), lblAppearance)
                    .AddTextInput(inpAppearance, OnAppearanceChanged, CairoFont.WhiteSmallText(), "eg-claiminfo-appearance")

                    .AddStaticText(Lang.Get("entityguard:gui-entityinfo-wearing"), CairoFont.WhiteSmallText(), lblWearing)
                    .AddTextInput(inpWearing, OnWearingChanged, CairoFont.WhiteSmallText(), "eg-claiminfo-wearing")

                    .AddStaticText(Lang.Get("entityguard:gui-entityinfo-maxchars", MaxChars), CairoFont.WhiteSmallText(), hintBounds)

                    .AddButton(Lang.Get("entityguard:gui-entityinfo-save"), OnSaveClicked, btnSave, EnumButtonStyle.Normal, "eg-claiminfo-save")
                    .AddButton(Lang.Get("entityguard:gui-entityinfo-cancel"), OnCancelClicked, btnCancel, EnumButtonStyle.Normal, "eg-claiminfo-cancel")

                .EndChildElements()
                .Compose();

            // Fill initial values.
            if (data != null)
            {
                SingleComposer.GetTextInput("eg-claiminfo-name")?.SetValue(data.NoteName ?? "");
                SingleComposer.GetTextInput("eg-claiminfo-appearance")?.SetValue(data.NoteAppearance ?? "");
                SingleComposer.GetTextInput("eg-claiminfo-wearing")?.SetValue(data.NoteWearing ?? "");
            }
        }

        void OnTitleBarCloseClicked()
        {
            TryClose();
        }

        void OnNameChanged(string text) { /* live validation is optional */ }
        void OnAppearanceChanged(string text) { }
        void OnWearingChanged(string text) { }

        bool OnSaveClicked()
        {
            if (data == null || string.IsNullOrEmpty(data.EgGuid) || channel == null)
            {
                TryClose();
                return true;
            }

            string name = SingleComposer.GetTextInput("eg-claiminfo-name")?.GetText() ?? "";
            string appearance = SingleComposer.GetTextInput("eg-claiminfo-appearance")?.GetText() ?? "";
            string wearing = SingleComposer.GetTextInput("eg-claiminfo-wearing")?.GetText() ?? "";

            // Hard client-side clamp (server enforces too).
            name = Clamp(name);
            appearance = Clamp(appearance);
            wearing = Clamp(wearing);

            channel.SendPacket(new EgClaimInfoSubmit
            {
                EgGuid = data.EgGuid,
                NoteName = name,
                NoteAppearance = appearance,
                NoteWearing = wearing
            });

            // Refresh /eg list for the player if it is open.
            channel.SendPacket(new EgListRequest());

            TryClose();
            return true;
        }

        bool OnCancelClicked()
        {
            TryClose();
            return true;
        }

        static string Clamp(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
            if (s.Length <= MaxChars) return s;
            return s.Substring(0, MaxChars);
        }
    }
}
