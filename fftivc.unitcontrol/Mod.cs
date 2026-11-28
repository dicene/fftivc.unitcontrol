using fftivc.unitcontrol.Configuration;
using fftivc.unitcontrol.Template;
using fftivc.unitcontrol.Template.Configuration;
using NenTools.ImGui.Interfaces;
using NenTools.ImGui.Interfaces.Shell;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using Reloaded.Hooks.ReloadedII.Interfaces;
using Reloaded.Memory;
using Reloaded.Memory.SigScan.ReloadedII.Interfaces;
using Reloaded.Mod.Interfaces;
using System.Diagnostics;
using System.Drawing;

namespace fftivc.unitcontrol
{
    public class Mod : ModBase
    {
        private readonly IModLoader _modLoader;

        private readonly Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks? _hooks;

        private readonly ILogger _logger;

        private readonly IMod _owner;

        private Config _configuration;

        private readonly IModConfig _modConfig;

        UIntPtr BattleUnitsBaseAddress;

        private const int BattleUnitsPatternLeaOffset = 0x2A;

        [Function(CallingConventions.Microsoft)]
        private delegate long TransitionIntoBattle();
        private IHook<TransitionIntoBattle> TransitionIntoBattle_Hook;
        UIntPtr TransitionIntoBattleAddress;

        private long TransitionIntoBattle_Replacement()
        {
            var ret = TransitionIntoBattle_Hook.OriginalFunction();

            UpdateUnitControl();

            return ret;
        }

        [Function(CallingConventions.Microsoft)]
        private delegate void rec_eventstatus(int unitIndex, int animId);
        private IHook<rec_eventstatus> rec_eventstatus_Hook;
        nint rec_eventstatus_Address;

        private void rec_eventstatus_Replacement(int unitIndex, int animId)
        {
            rec_eventstatus_Hook.OriginalFunction(unitIndex, animId);

            _logger.WriteLineAsync($"[{_modConfig.ModId}] rec_eventstatus: unitIndex: {unitIndex}, animId: {animId}.", Color.LightGreen);

            var pBattleUnit = BattleUnitsBaseAddress + (nuint)(BattleUnits.Stride * unitIndex);
            Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetSpriteSet, out var spriteSet);
            Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetIndex, out var unitIndexCurrent);
            Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetJob, out var job);
            Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetFlags2, out var flags2);
            Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetFlags1, out var flags1);
            Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetFlags2Mirror, out var flags2Mirror);

            var combinedFlags2 = (byte)(flags2 | flags2Mirror);

            if (_configuration.LoggingEnabled)
                _logger.WriteLine($"[{_modConfig.ModId}] Before: {unitIndex:d2} SpriteSet:0x{spriteSet:X2}, Index:0x{unitIndex:X2}, Job:0x{job:X2}, Flags1:0x{flags1:X2}, Flags2:0x{flags2:X2}, Flags2Copy:0x{flags2Mirror:X2}", Color.Goldenrod);

            UpdateUnitControl();

            if (_configuration.LoggingEnabled)
                _logger.WriteLine($"[{_modConfig.ModId}] After:  {unitIndex:d2} SpriteSet:0x{spriteSet:X2}, Index:0x{unitIndex:X2}, Job:0x{job:X2}, Flags1:0x{flags1:X2}, Flags2:0x{flags2:X2}, Flags2Copy:0x{flags2Mirror:X2}", Color.Goldenrod);
        }

        private const string NewEntryPattern = "48 63 05 ?? ?? ?? ?? 4C 8D 15 ?? ?? ?? ?? 48 C1 E0 ?? 42 88 4C 10";

        [Function(CallingConventions.Microsoft)]
        private delegate long NewEntry(int x, int y, short facingHi, short facingLo, short job, short a6, short a7, long pBattleUnit, int flag);
        private IHook<NewEntry> NewEntry_Hook;

        private const int ReapplyIntervalMs = 1000;

        private System.Threading.Timer? _reapplyTimer;

        private long NewEntry_Replacement(int x, int y, short facingHi, short facingLo, short job, short a6, short a7, long pBattleUnit, int flag)
        {
            var ret = NewEntry_Hook.OriginalFunction(x, y, facingHi, facingLo, job, a6, a7, pBattleUnit, flag);

            UpdateUnitControl();

            return ret;
        }

        private IImGui _imGui;
        private IImGuiShell _imGuiShell;

        private UnitControlSettingsMenu settingsMenu;

        public Mod(ModContext context)
        {
            _modLoader = context.ModLoader;
            _hooks = context.Hooks;
            _logger = context.Logger;
            _owner = context.Owner;
            _configuration = context.Configuration;
            _modConfig = context.ModConfig;

#if DEBUG
            // Attaches debugger in debug mode; ignored in release.
            Debugger.Launch();
#endif

            _logger.WriteLine($"[{_modConfig.ModId}] Loading UnitControl...");

            var startupScannerController = _modLoader.GetController<IStartupScanner>();
            if (startupScannerController == null || !startupScannerController.TryGetTarget(out var startupScanner))
            {
                _logger.WriteLineAsync($"[{_modConfig.ModId}] Unable to find startupScanner. Ensure Reloaded.Memory.SigScan is installed.", Color.OrangeRed);

                return;
            }

            Action<Reloaded.Memory.Sigscan.Definitions.Structs.PatternScanResult> findBattleUnitsBase = result =>
            {
                if (!result.Found)
                {
                    _logger.WriteLineAsync($"[{_modConfig.ModId}] Failed to find AoB pattern for BattleUnitsBase!", Color.OrangeRed);
                    return;
                }

                var battleUnitsBase_address = Process.GetCurrentProcess().MainModule.BaseAddress + result.Offset;

                _logger.WriteLineAsync($"[{_modConfig.ModId}] BattleUnitsBase AOB found at 0x{battleUnitsBase_address:X}.", Color.LightGreen);

                var lea_address = (nuint)(battleUnitsBase_address + BattleUnitsPatternLeaOffset);
                _logger.WriteLineAsync($"[{_modConfig.ModId}] lea_address at 0x{lea_address:X}.", Color.LightGreen);
                Memory.Instance.Read<int>(lea_address + 3, out int offsetAddress);
                _logger.WriteLineAsync($"[{_modConfig.ModId}] lea displacement 0x{offsetAddress:X}.", Color.LightGreen);
                BattleUnitsBaseAddress = (nuint)((nint)lea_address + 7 + offsetAddress);
                _logger.WriteLineAsync($"[{_modConfig.ModId}] BattleUnitsBase Address found at 0x{BattleUnitsBaseAddress:X}.", Color.LightGreen);
            };

            startupScanner.AddMainModuleScan("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 41 56 41 57 48 83 EC ?? 48 8B 05 ?? ?? ?? ?? 48 ?? ?? 48 89 44 24 ?? 48 63 F1 4C 8D 3D", findBattleUnitsBase);

            Action<Reloaded.Memory.Sigscan.Definitions.Structs.PatternScanResult> TransitionIntoBattleAction = result =>
            {
                if (!result.Found)
                {
                    _logger.WriteLineAsync($"[{_modConfig.ModId}] Failed to find AoB pattern for TransitionIntoBattle!", Color.OrangeRed);
                    return;
                }

                var TransitionIntoBattle_address = Process.GetCurrentProcess().MainModule.BaseAddress + result.Offset;

                _logger.WriteLineAsync($"[{_modConfig.ModId}] TransitionIntoBattle AOB found at 0x{TransitionIntoBattle_address:X}.", Color.LightGreen);

                var call_address = (nuint)(TransitionIntoBattle_address);
                _logger.WriteLineAsync($"[{_modConfig.ModId}] call at 0x{call_address:X}.", Color.LightGreen);
                Memory.Instance.Read<int>(call_address + 1, out int offsetAddress);
                _logger.WriteLineAsync($"[{_modConfig.ModId}] call displacement 0x{offsetAddress:X}.", Color.LightGreen);
                TransitionIntoBattleAddress = (nuint)((nint)call_address + 5 + offsetAddress);
                _logger.WriteLineAsync($"[{_modConfig.ModId}] TransitionIntoBattle Address found at 0x{TransitionIntoBattleAddress:X}.", Color.LightGreen);

                TransitionIntoBattle_Hook = _hooks!.CreateHook<TransitionIntoBattle>(TransitionIntoBattle_Replacement, (long)TransitionIntoBattleAddress).Activate();

                if (!TransitionIntoBattle_Hook.IsHookEnabled)
                {
                    _logger.WriteLineAsync($"[{_modConfig.ModId}] Failed to hook TransitionIntoBattle function at 0x{TransitionIntoBattleAddress:X}.", Color.OrangeRed);
                    return;
                }

                _logger.WriteLineAsync($"[{_modConfig.ModId}] Hooked TransitionIntoBattle function at 0x{TransitionIntoBattleAddress:X}.", Color.LightGreen);
            };
            startupScanner.AddMainModuleScan("E8 ?? ?? ?? ?? 48 8B 0D ?? ?? ?? ?? 48 85 C9 74 ?? E8 ?? ?? ?? ?? 48 8B 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 84 C0 74", TransitionIntoBattleAction);

            Action<Reloaded.Memory.Sigscan.Definitions.Structs.PatternScanResult> rec_eventstatus = result =>
            {
                if (!result.Found)
                {
                    _logger.WriteLineAsync($"[{_modConfig.ModId}] Failed to find AoB pattern for rec_eventstatus!", Color.OrangeRed);
                    return;
                }

                rec_eventstatus_Address = Process.GetCurrentProcess().MainModule.BaseAddress + result.Offset;


                rec_eventstatus_Hook = _hooks!.CreateHook<rec_eventstatus>(rec_eventstatus_Replacement, (long)rec_eventstatus_Address).Activate();

                if (!rec_eventstatus_Hook.IsHookEnabled)
                {
                    _logger.WriteLineAsync($"[{_modConfig.ModId}] Failed to hook rec_eventstatus function at 0x{rec_eventstatus_Address:X}.", Color.OrangeRed);
                    return;
                }

                _logger.WriteLineAsync($"[{_modConfig.ModId}] Hooked rec_eventstatus function at 0x{rec_eventstatus_Address:X}.", Color.LightGreen);
            };
            startupScanner.AddMainModuleScan("48 89 5C 24 ?? 89 54 24 ?? 55 56 57 41 54 41 55 41 56 41 57 48 83 EC ?? 45 33 F6 48 63 D9 66 44 39 35 ?? ?? ?? ?? 74 ?? 41 8D 4E ?? E8 ?? ?? ?? ?? 4C 63 C0 B9", rec_eventstatus);

            Action<Reloaded.Memory.Sigscan.Definitions.Structs.PatternScanResult> NewEntryAction = result =>
            {
                if (!result.Found)
                {
                    _logger.WriteLineAsync($"[{_modConfig.ModId}] Failed to find AoB pattern for NewEntry!", Color.OrangeRed);
                    return;
                }

                var newEntry_address = Process.GetCurrentProcess().MainModule.BaseAddress + result.Offset;

                _logger.WriteLineAsync($"[{_modConfig.ModId}] NewEntry AOB found at 0x{newEntry_address:X}.", Color.LightGreen);

                NewEntry_Hook = _hooks!.CreateHook<NewEntry>(NewEntry_Replacement, newEntry_address.ToInt64()).Activate();

                if (!NewEntry_Hook.IsHookEnabled)
                {
                    _logger.WriteLineAsync($"[{_modConfig.ModId}] Failed to hook NewEntry function at 0x{newEntry_address:X}.", Color.OrangeRed);
                    return;
                }

                _logger.WriteLineAsync($"[{_modConfig.ModId}] Hooked NewEntry function at 0x{newEntry_address:X}.", Color.LightGreen);
            };
            startupScanner.AddMainModuleScan(NewEntryPattern, NewEntryAction);

            var imGuiController = _modLoader.GetController<IImGui>();

            if (imGuiController?.TryGetTarget(out IImGui imGui) != true)
            {
                _logger.WriteLineAsync($"[{_modConfig.ModId}] ImGui not found.");
                return;
            }

            _imGui = imGui;

            var imGuiShellController = _modLoader.GetController<IImGuiShell>();

            if (imGuiShellController?.TryGetTarget(out IImGuiShell imGuiShell) != true)
            {
                _logger.WriteLineAsync($"[{_modConfig.ModId}] ImGuiShell not found.");
                return;
            }

            _imGuiShell = imGuiShell;

            settingsMenu = new UnitControlSettingsMenu(this);
            settingsMenu.imGui = imGui;
            imGuiShell.AddComponent(settingsMenu);

            _reapplyTimer = new System.Threading.Timer(_ => OnReapplyTick(), null, ReapplyIntervalMs, ReapplyIntervalMs);

            _logger.WriteLine($"[{_modConfig.ModId}] UnitControl loaded...");
        }

        public Config Configuration => _configuration;

        public void ApplyConfiguration()
        {
            _configuration.Save?.Invoke();

            UpdateUnitControl();
        }

        public void ResetConfigurationToDefaults()
        {
            _configuration.ResetToDefaults();
            ApplyConfiguration();
        }

        private void OnReapplyTick()
        {
            try
            {
                UpdateUnitControl();
            }
            catch (Exception ex)
            {
                if (_configuration.LoggingEnabled) _logger.WriteLine($"[{_modConfig.ModId}] Reapply tick failed: {ex.Message}", Color.OrangeRed);
            }
        }

        public void UpdateUnitControl(bool verbose = false)
        {
            if (BattleUnitsBaseAddress == 0)
            {
                return;
            }

            var configuration = _configuration;

            for (int i = 0; i < BattleUnits.Capacity; i++)
            {
                var pBattleUnit = BattleUnitsBaseAddress + (nuint)(BattleUnits.Stride * i);
                Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetSpriteSet, out var spriteSet);
                Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetIndex, out var unitIndex);
                Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetJob, out var job);
                Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetFlags2, out var flags2);
                Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetFlags1, out var flags1);
                Memory.Instance.Read<byte>(pBattleUnit + BattleUnits.OffsetFlags2Mirror, out var flags2Mirror);

                if (unitIndex == BattleUnits.EmptyIndex)
                {
                    continue;
                }

                var combinedFlags2 = (byte)(flags2 | flags2Mirror);

                var isGuest = (flags1 & BattleUnits.Flags1GuestMask) != 0;

                //var isGuest = (flags1 & BattleUnits.Flags1GuestMask) != 0
                //           || (flags2 & BattleUnits.Flags2NonCrystalMask) != 0;
                 
                if (isGuest)
                {
                    if (verbose && configuration.LoggingEnabled) _logger.WriteLine($"[{_modConfig.ModId}] {i:d2} Guest SpriteSet:0x{spriteSet:X2}, Index:0x{unitIndex:X2}, Job:0x{job:X2}, Flags1:0x{flags1:X2}, Flags2:0x{flags2:X2}, Flags2Copy:0x{flags2Mirror:X2}", Color.Goldenrod);
                    SetUnitControlled(pBattleUnit, flags2, flags2Mirror, combinedFlags2, configuration.ControlGuests, i, "Guest");
                }
                else if ((combinedFlags2 & BattleUnits.Flags2EnemyMask) != 0)
                {
                    // Marked as Team 1 or Team 2
                    if (verbose && configuration.LoggingEnabled) _logger.WriteLine($"[{_modConfig.ModId}] {i:d2} Enemy SpriteSet:0x{spriteSet:X2}, Index:0x{unitIndex:X2}, Job:0x{job:X2}, Flags1:0x{flags1:X2}, Flags2:0x{flags2:X2}, Flags2Copy:0x{flags2Mirror:X2}", Color.Salmon);
                    SetUnitControlled(pBattleUnit, flags2, flags2Mirror, combinedFlags2, configuration.ControlEnemies, i, "Enemy");
                }
                else
                {
                    if (verbose && configuration.LoggingEnabled) _logger.WriteLine($"[{_modConfig.ModId}] {i:d2} Player SpriteSet:0x{spriteSet:X2}, Index:0x{unitIndex:X2}, Job:0x{job:X2}, Flags1:0x{flags1:X2}, Flags2:0x{flags2:X2}, Flags2Copy:0x{flags2Mirror:X2}", Color.Green);
                    SetUnitControlled(pBattleUnit, flags2, flags2Mirror, combinedFlags2, configuration.ControlPlayerUnits, i, "Player");
                }
            }
        }

        private void SetUnitControlled(nuint pBattleUnit, byte flags2, byte flags2Mirror, byte combinedFlags2, bool shouldControl, int slot, string label)
        {
            if (shouldControl == ((flags2 & BattleUnits.Flags2HumanControl) != 0) && ((flags2Mirror & BattleUnits.Flags2HumanControl) != 0))
            {
                return;
            }

            if (_configuration.LoggingEnabled) _logger.WriteLine($"[{_modConfig.ModId}] {slot:d2} {label} -> {(shouldControl ? "Giving" : "Removing")} control");

            var control = BattleUnits.Flags2HumanControl;
            Memory.Instance.Write<byte>(pBattleUnit + BattleUnits.OffsetFlags2, shouldControl ? (byte)(flags2 | control) : (byte)(flags2 & ~control));
            Memory.Instance.Write<byte>(pBattleUnit + BattleUnits.OffsetFlags2Mirror, shouldControl ? (byte)(flags2Mirror | control) : (byte)(flags2Mirror & ~control));
        }

        #region Standard Overrides
        public override void Disposing()
        {
            _reapplyTimer?.Dispose();
            _reapplyTimer = null;
        }

        public override void ConfigurationUpdated(Config configuration)
        {
            var previous = _configuration;
            _configuration = configuration;

            // The template reloads the config from disk on every write, including the writes we make
            // ourselves from the settings overlay. Re-applying only when a value actually changed
            // keeps a checkbox toggle down to a single pass over the units instead of running the
            // loop a second time on the file watcher's thread.
            var changed = previous.LoggingEnabled != configuration.LoggingEnabled
                       || previous.ControlGuests != configuration.ControlGuests
                       || previous.ControlEnemies != configuration.ControlEnemies
                       || previous.ControlPlayerUnits != configuration.ControlPlayerUnits;

            if (configuration.LoggingEnabled) _logger.WriteLine($"[{_modConfig.ModId}] Config Updated: {(changed ? "Applying" : "No change, skipping apply")}");

            if (changed)
            {
                UpdateUnitControl();
            }
        }
        #endregion

        #region For Exports, Serialization etc.
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
        public Mod() { }
#pragma warning restore CS8618
        #endregion
    }
}