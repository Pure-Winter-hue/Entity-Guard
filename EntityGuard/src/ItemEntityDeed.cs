using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace EntityGuard.src
{
    public class ItemEntityDeed : Item
    {
        const double MaxRange = 6.0;

        public override void OnHeldInteractStart(ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel, bool firstEvent, ref EnumHandHandling handling)
        {
            if (!firstEvent) return;

            if (entitySel?.Entity == null) return;

            // Always consume the interaction so the server receives the attempt and can provide feedback.
            // (Doing range checks client-side can cause "silent failures" under lag or after rapid target switching.)
            handling = EnumHandHandling.PreventDefault;

            // Only the server should validate range/claim logic and send chat feedback.
            if (byEntity.World.Side != EnumAppSide.Server) return;

            var eplr = byEntity as EntityPlayer;
            var splr = eplr?.Player as IServerPlayer;
            if (splr == null) return;

            var sys = byEntity.Api.ModLoader.GetModSystem<EntityGuardSystem>();

            // 700ms deed cooldown (spam guard).
            if (sys != null && !sys.TryConsumeDeedCooldown(splr))
            {
                return;
            }

            // Range check (server pos is authoritative)
            double dx = byEntity.ServerPos.X - entitySel.Entity.ServerPos.X;
            double dy = byEntity.ServerPos.Y - entitySel.Entity.ServerPos.Y;
            double dz = byEntity.ServerPos.Z - entitySel.Entity.ServerPos.Z;
            if (dx * dx + dy * dy + dz * dz > MaxRange * MaxRange)
            {
                // Use the system notifier so this shows consistently with other EntityGuard messages.
                if (sys != null) sys.NotifyPlayer(splr, "Too far away to use the deed.");
                else splr.SendMessage(EntityGuardSystem.MessageGroupId, "Too far away to use the deed.", EnumChatType.Notification);
                return;
            }

            if (sys != null)
            {
                sys.ToggleClaim(splr, entitySel.Entity);
            }
            else
            {
                // Extremely defensive: if the system isn't available for some reason, don't fail silently.
                splr.SendMessage(EntityGuardSystem.MessageGroupId, "EntityGuard system is not available on the server.", EnumChatType.Notification);
            }
        }

        public override string GetHeldItemName(ItemStack itemStack)
        {
            return "Entity Deed";
        }
    }
}
