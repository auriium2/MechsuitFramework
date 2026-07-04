using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CombatExtended;
using HarmonyLib;
using RimWorld;
using Verse;

namespace Exosuit.CE
{
    // CE弹链供弹Patch
    [HarmonyPatch]
    public static class CEPatches
    {
        // 调试开关
        private const bool DebugLog = false;
        
        private static void Log(string message)
        {
            if (DebugLog)
                Verse.Log.Message($"[AmmoBackpack] {message}");
        }
        
        // 记录来自弹药背包的虚拟弹药
        private static readonly Dictionary<Thing, CompAmmoBackpack> AmmoFromBackpack = new();

        // 每帧被 CE 高频轮询的 5 个 getter（CurAmmoProjectile / HasAmmo / CanBeFiredNow /
        // EmptyMagazine / CurMagCount）都要解析"这把武器当前对应的弹药背包"，而对绝大多数
        // 没有背包的武器（袭击者、炮塔枪械等）这条路径每次轮询都要先调用 CompAmmoUser.Holder
        // 再扫描 apparel，纯属浪费——这正是性能分析里 CompAmmoUser:get_Holder 高居榜首的原因。
        // 这里按武器做一层"同 tick"缓存：同一游戏 tick 内（包含暂停时渲染的多帧）复用背包解析
        // 结果。游戏状态只在 tick 内变化，因此同 tick 复用与逐次重算行为完全一致；背包的实时
        // 弹药状态仍由各 postfix 自行读取，缓存的只是"选中哪个背包"。ConditionalWeakTable 在
        // 武器被 GC 时自动清除条目，不会泄漏。
        private sealed class WeaponBackpackCache
        {
            public int tick = int.MinValue;
            public int gen = -1;
            public CompAmmoBackpack backpack;
        }

        private static readonly ConditionalWeakTable<CompAmmoUser, WeaponBackpackCache> WeaponBackpackCacheTable = new();

        // 任何弹药背包的穿脱都会自增此代数，令所有已缓存的武器解析结果立即失效——这样即便在
        // 同一 tick 内穿上/脱下背包，也会被立刻反映，缓存与逐次重算完全等价。
        private static int WeaponBackpackCacheGeneration;
        
        #region 背包实例缓存（委托给 AmmoBackpackRegistry）

        [HarmonyPatch(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.Wear))]
        [HarmonyPostfix]
        public static void Wear_Postfix(Pawn_ApparelTracker __instance, Apparel newApparel)
        {
            var comp = newApparel.TryGetComp<CompAmmoBackpack>();
            if (comp == null) return;
            AmmoBackpackRegistry.OnWear(__instance.pawn, comp);
            WeaponBackpackCacheGeneration++;
        }

        [HarmonyPatch(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.Remove))]
        [HarmonyPostfix]
        public static void Remove_Postfix(Pawn_ApparelTracker __instance, Apparel ap)
        {
            var comp = ap.TryGetComp<CompAmmoBackpack>();
            if (comp == null) return;
            AmmoBackpackRegistry.OnRemove(__instance.pawn, comp);
            WeaponBackpackCacheGeneration++;
        }

        #endregion
        
        #region Notify_ShotFired Patch，开火时从背包消耗弹药
        
        [HarmonyPatch(typeof(CompAmmoUser), nameof(CompAmmoUser.Notify_ShotFired))]
        [HarmonyPrefix]
        public static bool Notify_ShotFired_Prefix(CompAmmoUser __instance, int ammoConsumedPerShot)
        {
            var holder = __instance.Holder;
            if (holder == null) return true;
            
            var backpack = GetAmmoBackpackForWeapon(holder, __instance);
            Log($"ShotFired: backpack={backpack != null}, weaponAmmoSet={__instance.Props?.ammoSet?.defName}");
            if (backpack == null) return true;
            
            Log($"ShotFired: IsMixMode={backpack.IsMixMode}, HasAmmo={backpack.HasAmmo}, SelectedAmmo={backpack.SelectedAmmo?.defName}");
            if (!backpack.HasAmmo) return true;
            
            int toConsume = ammoConsumedPerShot > 0 ? ammoConsumedPerShot : 1;
            
            // 根据模式分流处理
            if (backpack.IsMixMode)
                return HandleMixModeShotFired(backpack, toConsume);
            else
                return HandleNormalModeShotFired(__instance, backpack, toConsume);
        }
        
        // 混装模式消耗弹药
        private static bool HandleMixModeShotFired(CompAmmoBackpack backpack, int toConsume)
        {
            if (backpack.TryConsumeMixAmmoWithType(toConsume, out _))
                return false;
            return true;
        }
        
        // 单装模式消耗弹药
        private static bool HandleNormalModeShotFired(CompAmmoUser compAmmo, CompAmmoBackpack backpack, int toConsume)
        {
            Log($"NormalMode ShotFired: SelectedAmmo={backpack.SelectedAmmo?.defName}, Count={backpack.CurrentAmmoCount}");
            if (backpack.SelectedAmmo == null) return true;
            
            bool inSet = IsAmmoInSet(compAmmo, backpack.SelectedAmmo);
            Log($"NormalMode ShotFired: IsAmmoInSet={inSet}, weaponAmmoSet={compAmmo.Props?.ammoSet?.defName}");
            if (!inSet) return true;
            
            if (backpack.CurrentAmmoCount >= toConsume)
            {
                backpack.CurrentAmmoCount -= toConsume;
                Log($"NormalMode ShotFired: 消耗成功, 剩余={backpack.CurrentAmmoCount}");
                return false;
            }
            
            Log($"NormalMode ShotFired: 弹药不足");
            return true;
        }
        
        #endregion
        
        #region HasAmmo Patch
        
        [HarmonyPatch(typeof(CompAmmoUser), nameof(CompAmmoUser.HasAmmo), MethodType.Getter)]
        [HarmonyPostfix]
        public static void HasAmmo_Postfix(CompAmmoUser __instance, ref bool __result)
        {
            if (__result) return;
            
            var backpack = ResolveBackpackCached(__instance);
            if (backpack == null) return;
            if (!backpack.HasAmmo) return;
            
            if (backpack.IsMixMode)
            {
                var currentAmmo = backpack.CurrentFireAmmo;
                if (currentAmmo != null && IsAmmoInSet(__instance, currentAmmo))
                    __result = true;
            }
            else
            {
                if (backpack.SelectedAmmo != null && IsAmmoInSet(__instance, backpack.SelectedAmmo))
                    __result = true;
            }
        }
        
        #endregion
        
        #region CanBeFiredNow Patch
        
        [HarmonyPatch(typeof(CompAmmoUser), nameof(CompAmmoUser.CanBeFiredNow), MethodType.Getter)]
        [HarmonyPostfix]
        public static void CanBeFiredNow_Postfix(CompAmmoUser __instance, ref bool __result)
        {
            if (__result) return;
            
            var backpack = ResolveBackpackCached(__instance);
            if (backpack == null) return;
            if (!backpack.HasAmmo) return;
            
            if (backpack.IsMixMode)
            {
                var currentAmmo = backpack.CurrentFireAmmo;
                if (currentAmmo != null && IsAmmoInSet(__instance, currentAmmo))
                    __result = true;
            }
            else
            {
                if (backpack.SelectedAmmo != null && IsAmmoInSet(__instance, backpack.SelectedAmmo))
                    __result = true;
            }
        }
        
        #endregion
        
        #region EmptyMagazine Patch，背包有弹药时弹匣不算空
        
        [HarmonyPatch(typeof(CompAmmoUser), nameof(CompAmmoUser.EmptyMagazine), MethodType.Getter)]
        [HarmonyPostfix]
        public static void EmptyMagazine_Postfix(CompAmmoUser __instance, ref bool __result)
        {
            if (!__result) return;
            
            var backpack = ResolveBackpackCached(__instance);
            if (backpack == null) return;
            if (!backpack.HasAmmo) return;
            
            // 背包有弹药时弹匣不算空
            if (backpack.IsMixMode)
            {
                var currentAmmo = backpack.CurrentFireAmmo;
                if (currentAmmo != null && IsAmmoInSet(__instance, currentAmmo))
                    __result = false;
            }
            else
            {
                if (backpack.SelectedAmmo != null && IsAmmoInSet(__instance, backpack.SelectedAmmo))
                    __result = false;
            }
        }
        
        #endregion
        
        #region CurMagCount Patch，背包有弹药时返回虚拟弹匣数量
        
        [HarmonyPatch(typeof(CompAmmoUser), nameof(CompAmmoUser.CurMagCount), MethodType.Getter)]
        [HarmonyPostfix]
        public static void CurMagCount_Postfix(CompAmmoUser __instance, ref int __result)
        {
            if (__result > 0) return;
            
            var backpack = ResolveBackpackCached(__instance);
            if (backpack == null) return;
            if (!backpack.HasAmmo) return;
            
            // 背包有弹药时返回虚拟弹匣量
            if (backpack.IsMixMode)
            {
                var currentAmmo = backpack.CurrentFireAmmo;
                if (currentAmmo != null && IsAmmoInSet(__instance, currentAmmo))
                    __result = 1;
            }
            else
            {
                if (backpack.SelectedAmmo != null && IsAmmoInSet(__instance, backpack.SelectedAmmo))
                    __result = 1;
            }
        }
        
        #endregion
        
        #region TryStartReload Patch，背包有弹药时阻止重装
        
        [HarmonyPatch(typeof(CompAmmoUser), nameof(CompAmmoUser.TryStartReload))]
        [HarmonyPrefix]
        public static bool TryStartReload_Prefix(CompAmmoUser __instance)
        {
            var holder = __instance.Holder;
            if (holder == null) return true;
            
            var backpack = GetAmmoBackpackForWeapon(holder, __instance);
            if (backpack == null) return true;
            if (!backpack.HasAmmo) return true;
            
            // 两种模式都需要：背包有弹药时阻止重装
            if (backpack.IsMixMode)
            {
                var currentAmmo = backpack.CurrentFireAmmo;
                if (currentAmmo != null && IsAmmoInSet(__instance, currentAmmo))
                    return false;
            }
            else
            {
                if (backpack.SelectedAmmo != null && IsAmmoInSet(__instance, backpack.SelectedAmmo))
                    return false;
            }
            
            return true;
        }
        
        #endregion
        
        #region TryPrepareShot Patch
        
        [HarmonyPatch(typeof(CompAmmoUser), nameof(CompAmmoUser.TryPrepareShot))]
        [HarmonyPrefix]
        public static bool TryPrepareShot_Prefix(CompAmmoUser __instance, ref bool __result)
        {
            var holder = __instance.Holder;
            if (holder == null) return true;
            
            var backpack = GetAmmoBackpackForWeapon(holder, __instance);
            if (backpack == null) return true;
            if (!backpack.HasAmmo) return true;
            
            if (backpack.IsMixMode)
            {
                // 混装模式：跳过原方法
                var currentAmmo = backpack.CurrentFireAmmo;
                if (currentAmmo == null) return true;
                if (!IsAmmoInSet(__instance, currentAmmo)) return true;
                
                __result = true;
                return false;
            }
            else
            {
                // 单装模式：跳过原方法，设置正确的弹药类型
                if (backpack.SelectedAmmo == null) return true;
                if (!IsAmmoInSet(__instance, backpack.SelectedAmmo)) return true;
                
                // 同步武器的当前弹药类型
                if (__instance.CurrentAmmo != backpack.SelectedAmmo)
                    __instance.CurrentAmmo = backpack.SelectedAmmo;
                
                __result = true;
                return false;
            }
        }
        
        #endregion
        
        #region CurAmmoProjectile Patch，返回正确的弹丸
        
        [HarmonyPatch(typeof(CompAmmoUser), nameof(CompAmmoUser.CurAmmoProjectile), MethodType.Getter)]
        [HarmonyPostfix]
        public static void CurAmmoProjectile_Postfix(CompAmmoUser __instance, ref ThingDef __result)
        {
            var backpack = ResolveBackpackCached(__instance);
            if (backpack == null) return;
            if (!backpack.HasAmmo) return;
            
            AmmoDef targetAmmo = null;
            
            if (backpack.IsMixMode)
            {
                // 混装模式：优先使用上次消耗的弹药
                targetAmmo = backpack.LastConsumedAmmo ?? backpack.CurrentFireAmmo;
            }
            else
            {
                // 单装模式：使用选择的弹药
                targetAmmo = backpack.SelectedAmmo;
            }
            
            if (targetAmmo == null) return;
            
            // 从弹药组中找到对应的弹丸
            var ammoSet = __instance.Props?.ammoSet;
            if (ammoSet == null) return;
            
            foreach (var link in ammoSet.ammoTypes)
            {
                if (link.ammo == targetAmmo)
                {
                    __result = link.projectile;
                    return;
                }
            }
        }
        
        #endregion
        
        #region TryFindAmmoInInventory Patch，装填时使用背包弹药（仅单装模式）
        
        [HarmonyPatch(typeof(CompAmmoUser), nameof(CompAmmoUser.TryFindAmmoInInventory))]
        [HarmonyPostfix]
        public static void TryFindAmmoInInventory_Postfix(
            CompAmmoUser __instance, 
            ref Thing ammoThing, 
            ref bool __result)
        {
            if (__result) return;
            
            var backpack = ResolveBackpackCached(__instance);
            if (backpack == null) return;
            if (!backpack.HasAmmo) return;
            
            // 混装模式不允许装填到武器弹匣
            if (backpack.IsMixMode) return;
            
            // 单装模式：检查弹药兼容性
            if (backpack.SelectedAmmo == null) return;
            if (!IsAmmoInSet(__instance, backpack.SelectedAmmo)) return;
            
            // 同步武器选择
            if (backpack.SelectedAmmo != __instance.SelectedAmmo)
                __instance.SelectedAmmo = backpack.SelectedAmmo;
            
            ammoThing = CreateVirtualAmmo(backpack);
            if (ammoThing != null)
            {
                __result = true;
                AmmoFromBackpack[ammoThing] = backpack;
            }
        }
        
        #endregion
        
        #region LoadAmmo Patch
        
        [HarmonyPatch(typeof(CompAmmoUser), nameof(CompAmmoUser.LoadAmmo))]
        [HarmonyPrefix]
        public static void LoadAmmo_Prefix(CompAmmoUser __instance, Thing ammo)
        {
            if (ammo == null) return;
            if (!AmmoFromBackpack.TryGetValue(ammo, out var backpack)) return;
            
            int magSize = __instance.MagSize;
            int curMag = __instance.CurMagCount;
            int needed = __instance.Props.reloadOneAtATime ? 1 : (magSize - curMag);
            
            int toConsume = System.Math.Min(needed, backpack.CurrentAmmoCount);
            backpack.CurrentAmmoCount -= toConsume;
            ammo.stackCount = toConsume;
        }
        
        [HarmonyPatch(typeof(CompAmmoUser), nameof(CompAmmoUser.LoadAmmo))]
        [HarmonyPostfix]
        public static void LoadAmmo_Postfix(Thing ammo)
        {
            if (ammo != null)
                AmmoFromBackpack.Remove(ammo);
        }
        
        #endregion
        
        #region 辅助方法

        // 委托给AmmoBackpackRegistry
        public static CompAmmoBackpack GetAmmoBackpackForWeapon(Pawn pawn, CompAmmoUser compAmmo)
            => AmmoBackpackRegistry.GetForWeapon(pawn, compAmmo);

        // 高频 getter 专用：解析武器对应背包，并按"同 tick"缓存以消除重复的 Holder 解析与
        // apparel 扫描。缓存未命中或不在游戏内时，退化为直接解析（与原逻辑等价）。
        private static CompAmmoBackpack ResolveBackpackCached(CompAmmoUser compAmmo)
        {
            int tick = Find.TickManager?.TicksGame ?? int.MinValue;

            // 不在游戏内（主菜单/加载等）不缓存，直接解析。
            if (tick == int.MinValue)
            {
                var holderNow = compAmmo.Holder;
                return holderNow == null ? null : GetAmmoBackpackForWeapon(holderNow, compAmmo);
            }

            int gen = WeaponBackpackCacheGeneration;
            if (WeaponBackpackCacheTable.TryGetValue(compAmmo, out var cache) && cache.tick == tick && cache.gen == gen)
                return cache.backpack;

            var holder = compAmmo.Holder;
            var backpack = holder == null ? null : GetAmmoBackpackForWeapon(holder, compAmmo);

            cache = WeaponBackpackCacheTable.GetValue(compAmmo, static _ => new WeaponBackpackCache());
            cache.tick = tick;
            cache.gen = gen;
            cache.backpack = backpack;
            return backpack;
        }

        public static CompAmmoBackpack GetAmmoBackpack(Pawn pawn)
            => AmmoBackpackRegistry.GetActive(pawn);

        public static List<IAmmoStorage> GetAllAmmoStorages(Pawn pawn)
            => AmmoBackpackRegistry.GetAllStorages(pawn);

        public static List<CompAmmoBackpack> GetAllAmmoBackpacks(Pawn pawn)
            => AmmoBackpackRegistry.GetAll(pawn);

        public static CompAmmoBackpack GetAmmoBackpackForAmmoSet(Pawn pawn, AmmoSetDef ammoSet)
            => AmmoBackpackRegistry.GetForAmmoSet(pawn, ammoSet);
        
        // 检查弹药是否在武器的弹药组中
        private static bool IsAmmoInSet(CompAmmoUser compAmmo, AmmoDef ammoDef)
        {
            if (ammoDef == null) return false;
            
            var ammoSet = compAmmo.Props?.ammoSet;
            if (ammoSet == null) return false;
            
            foreach (var link in ammoSet.ammoTypes)
            {
                if (link.ammo == ammoDef)
                    return true;
            }
            
            return false;
        }
        
        private static Thing CreateVirtualAmmo(CompAmmoBackpack backpack)
        {
            if (backpack.SelectedAmmo == null) return null;
            if (backpack.CurrentAmmoCount <= 0) return null;
            
            var ammo = ThingMaker.MakeThing(backpack.SelectedAmmo);
            ammo.stackCount = backpack.CurrentAmmoCount;
            return ammo;
        }
        
        #endregion

        #region MechData回调

        private struct BackpackSnapshot
        {
            public AmmoDef selectedAmmo;
            public AmmoDef pendingAmmo;
            public int ammoCount;
            public AmmoSetDef linkedAmmoSet;
            public bool isMixMode;
            public List<AmmoMixEntry> mixEntries;
            public int mixFireIndex;
            public bool needsEjectToEmpty;
            public bool isActiveBackpack;
        }

        // 支持同帧多背包并发保存
        private static readonly Dictionary<Thing, BackpackSnapshot> Snapshots = new();

        public static void RegisterMechDataCallbacks()
        {
            MechData.OnInitData += SaveBackpackData;
            MechData.OnRestoreToItem += RestoreBackpackData;
            MechData.OnRestoreToMech += RestoreBackpackData;
        }

        private static void SaveBackpackData(Thing thing)
        {
            var comp = thing.TryGetComp<CompAmmoBackpack>();
            if (comp == null) return;

            var snap = new BackpackSnapshot
            {
                selectedAmmo      = comp.SelectedAmmo,
                pendingAmmo       = comp.PendingAmmo,
                ammoCount         = comp.CurrentAmmoCount,
                linkedAmmoSet     = comp.LinkedAmmoSet,
                isMixMode         = comp.IsMixMode,
                mixFireIndex      = comp.IsMixMode ? comp.GetMixFireIndex() : 0,
                needsEjectToEmpty = comp.NeedsClear,
                isActiveBackpack  = comp.IsActiveBackpack,
            };

            if (comp.IsMixMode && comp.MixEntries != null)
            {
                snap.mixEntries = new List<AmmoMixEntry>();
                foreach (var entry in comp.MixEntries)
                    snap.mixEntries.Add(entry.DeepCopy());
            }

            Snapshots[thing] = snap;
        }

        private static void RestoreBackpackData(Thing target)
        {
            var comp = target.TryGetComp<CompAmmoBackpack>();
            if (comp == null) return;
            if (!Snapshots.TryGetValue(target, out var snap)) return;
            Snapshots.Remove(target);

            if (snap.linkedAmmoSet != null)
                comp.LinkedAmmoSet = snap.linkedAmmoSet;

            comp.IsActiveBackpack = snap.isActiveBackpack;

            if (snap.isMixMode && snap.mixEntries != null && snap.mixEntries.Count > 0)
            {
                comp.RestoreMixMode(snap.mixEntries, snap.mixFireIndex);
            }
            else if (snap.selectedAmmo != null)
            {
                comp.SelectedAmmo = snap.selectedAmmo;
                comp.CurrentAmmoCount = snap.ammoCount;
            }

            if (snap.pendingAmmo != null)
                comp.SetPendingAmmo(snap.pendingAmmo);

            if (snap.needsEjectToEmpty)
                comp.SetNeedsEjectToEmpty(true);
        }

        #endregion
    }
}
