using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using UnityEngine;
using Verse;
using Verse.Sound;
using Verse.Steam;
#if RIMWORLD_1_7
using Waylith.Windowing;
using Waylith.Windowing.Backends.Win32;
#endif

namespace ExtraMouseKeybinds
{
    [Flags]
    public enum ExtraModifier
    {
        Default = 0,
        Ctrl = 1,
        Alt = 2,
        Shift = 4
    }
    public static class ExtraBindingModifierState
    {
        public static Dictionary<string, ExtraModifier> WorkingModifiers;
        internal static KeyPrefsData EditingData;

        public static void BeginEditing()
        {
            EditingData = null;
            ExtraMouseKeybindsSettings settings = ExtraMouseKeybindsMod.Settings;

            WorkingModifiers = settings?.bindingModifiers != null
                ? new Dictionary<string, ExtraModifier>(settings.bindingModifiers)
                : new Dictionary<string, ExtraModifier>();
        }

        public static void ClearWorking()
        {
            if (WorkingModifiers == null)
            {
                BeginEditing();
            }

            WorkingModifiers.Clear();
        }

        public static void Commit()
        {
            ExtraMouseKeybindsSettings settings = ExtraMouseKeybindsMod.Settings;

            if (settings == null)
            {
                return;
            }

            settings.bindingModifiers = WorkingModifiers != null
                ? new Dictionary<string, ExtraModifier>(WorkingModifiers)
                : new Dictionary<string, ExtraModifier>();

            Patch_KeyBindingDef_KeyDownEvent.InvalidateManagedKeyCache();
            settings.Write();
        }

        internal static void EndEditing()
        {
            EditingData = null;
            WorkingModifiers = null;
        }

        public static ExtraModifier Get(KeyBindingDef keyDef, KeyPrefs.BindingSlot slot)
        {
            return Read(WorkingModifiers ?? ExtraMouseKeybindsMod.Settings?.bindingModifiers, keyDef, slot);
        }

        internal static ExtraModifier Read(Dictionary<string, ExtraModifier> source,
            KeyBindingDef keyDef, KeyPrefs.BindingSlot slot)
        {
            if (source == null || source.Count == 0)
            {
                return ExtraModifier.Default;
            }

            string id = Patch_DialogDefineBinding_DoWindowContents.MakeBindingId(keyDef, slot);

            return source.TryGetValue(id, out ExtraModifier modifier)
                ? modifier
                : ExtraModifier.Default;
        }

        public static void Set(KeyBindingDef keyDef, KeyPrefs.BindingSlot slot, ExtraModifier modifier)
        {
            if (WorkingModifiers == null)
            {
                BeginEditing();
            }

            string id = Patch_DialogDefineBinding_DoWindowContents.MakeBindingId(keyDef, slot);

            if (modifier == ExtraModifier.Default)
            {
                WorkingModifiers.Remove(id);
            }
            else
            {
                WorkingModifiers[id] = modifier;
            }
        }
    }
    public class ExtraMouseKeybindsSettings : ModSettings
    {
        public const int CurrentSettingsVersion = 1;

        public int settingsVersion = CurrentSettingsVersion;

        public bool dollyMouse0 = false;
        public bool dollyMouse1 = false;
        public bool dollyMouse2 = true;
        public bool dollyMouse3 = true;
        public bool dollyMouse4 = true;
        public bool dollyMouse5 = false;
        public bool dollyMouse6 = false;

        internal int DollyButtons =>
            (dollyMouse0 ? 1 : 0) | (dollyMouse1 ? 2 : 0) | (dollyMouse2 ? 4 : 0) |
            (dollyMouse3 ? 8 : 0) | (dollyMouse4 ? 16 : 0) |
            (dollyMouse5 ? 32 : 0) | (dollyMouse6 ? 64 : 0);

        public KeyCode dollyKeyA = KeyCode.None;
        public KeyCode dollyKeyB = KeyCode.None;
        public ExtraModifier dollyModifierA = ExtraModifier.Default;
        public ExtraModifier dollyModifierB = ExtraModifier.Default;

        public bool closeTabMouse3 = false;
        public bool closeTabMouse4 = false;
        public bool closeTabMouse5 = false;
        public bool closeTabMouse6 = false;

        public bool holdMouse3 = false;
        public bool holdMouse4 = false;
        public bool holdMouse5 = false;
        public bool holdMouse6 = false;

        public Dictionary<string, ExtraModifier> bindingModifiers = new Dictionary<string, ExtraModifier>();

        public override void ExposeData()
        {
            Scribe_Values.Look(
                ref settingsVersion,
                "settingsVersion",
                CurrentSettingsVersion,
                forceSave: true
            );

            Scribe_Values.Look(ref dollyMouse0, "dollyMouse0", false);
            Scribe_Values.Look(ref dollyMouse1, "dollyMouse1", false);
            Scribe_Values.Look(ref dollyMouse2, "dollyMouse2", true);
            Scribe_Values.Look(ref dollyMouse3, "dollyMouse3", true);
            Scribe_Values.Look(ref dollyMouse4, "dollyMouse4", true);
            Scribe_Values.Look(ref dollyMouse5, "dollyMouse5", false);
            Scribe_Values.Look(ref dollyMouse6, "dollyMouse6", false);

            Scribe_Values.Look(ref dollyKeyA, "dollyKeyA", KeyCode.None);
            Scribe_Values.Look(ref dollyKeyB, "dollyKeyB", KeyCode.None);
            Scribe_Values.Look(ref dollyModifierA, "dollyModifierA", ExtraModifier.Default);
            Scribe_Values.Look(ref dollyModifierB, "dollyModifierB", ExtraModifier.Default);

            Scribe_Values.Look(ref closeTabMouse3, "closeTabMouse3", false);
            Scribe_Values.Look(ref closeTabMouse4, "closeTabMouse4", false);
            Scribe_Values.Look(ref closeTabMouse5, "closeTabMouse5", false);
            Scribe_Values.Look(ref closeTabMouse6, "closeTabMouse6", false);

            Scribe_Values.Look(ref holdMouse3, "holdMouse3", false);
            Scribe_Values.Look(ref holdMouse4, "holdMouse4", false);
            Scribe_Values.Look(ref holdMouse5, "holdMouse5", false);
            Scribe_Values.Look(ref holdMouse6, "holdMouse6", false);

            Scribe_Collections.Look(
                ref bindingModifiers,
                "bindingModifiers",
                LookMode.Value,
                LookMode.Value
                );

            if (Scribe.mode == LoadSaveMode.PostLoadInit && bindingModifiers == null)
            {
                bindingModifiers = new Dictionary<string, ExtraModifier>();
            }
        }
    }

    internal static class ExtraInput
    {
        internal const int BasicButtons = 0x07;
        internal const int SideButtons = 0x18;
        internal const int NativeButtons = 0x60;
        internal const int ExtraButtons = SideButtons | NativeButtons;
        internal const int AllButtons = BasicButtons | ExtraButtons;
        internal const ExtraModifier Modifiers = ExtraModifier.Ctrl | ExtraModifier.Alt | ExtraModifier.Shift;

        internal static ExtraModifier KeyModifier(KeyCode key)
        {
            switch (key)
            {
                case KeyCode.LeftControl:
                case KeyCode.RightControl: return ExtraModifier.Ctrl;
                case KeyCode.LeftAlt:
                case KeyCode.RightAlt: return ExtraModifier.Alt;
                case KeyCode.LeftShift:
                case KeyCode.RightShift: return ExtraModifier.Shift;
                default: return ExtraModifier.Default;
            }
        }

        internal static ExtraModifier HeldModifiers()
        {
            ExtraModifier held = ExtraModifier.Default;
            if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) held |= ExtraModifier.Ctrl;
            if (Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt)) held |= ExtraModifier.Alt;
            if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) held |= ExtraModifier.Shift;
            return held;
        }

        // A modifier may itself be the main key, for example Shift + LeftControl.
        internal static bool Matches(KeyCode key, ExtraModifier required, ExtraModifier held)
        {
            ExtraModifier mask = Modifiers & ~KeyModifier(key);
            return (held & mask) == (required & mask);
        }

        internal static KeyCode MouseKey(int button) =>
            (uint)button <= 6 ? (KeyCode)((int)KeyCode.Mouse0 + button) : KeyCode.None;

        internal static int MouseMask(KeyCode key)
        {
            int button = (int)key - (int)KeyCode.Mouse0;
            return (uint)button <= 6 ? 1 << button : 0;
        }

        internal static KeyCode EventKey(Event ev)
        {
            if (ev == null) return KeyCode.None;
            if (ev.type == EventType.KeyDown) return ev.keyCode;
            return ev.type == EventType.MouseDown ? MouseKey(ev.button) : KeyCode.None;
        }

        internal static void Connect(int buttons)
        {
#if RIMWORLD_1_7
            if ((buttons & SideButtons) != 0) ExtraMouseClickState17.EnsureConnected();
            if ((buttons & NativeButtons) != 0) ExtraMouseButtons17.EnsureConnected();
#endif
        }

        // Capture dialogs read live edges. Gameplay caches the same sources once per frame.
        internal static bool Pressed(int button)
        {
#if RIMWORLD_1_7
            if (((ExtraMouseClickState17.DownButtons | ExtraMouseButtons17.DownButtons) & (1 << button)) != 0)
                return true;
#endif
            return Input.GetMouseButtonDown(button);
        }
    }

    internal static class ExtraMouseInputState
    {
        private static int sampledFrame = -1;
        private static int sampledButtons;

        public static int DownButtons { get; private set; }
        public static int HeldButtons { get; private set; }

        internal static void Invalidate() => sampledFrame = -1;

        public static int Refresh(int mouseButtonMask)
        {
            int frame = Time.frameCount;

            if (sampledFrame != frame)
            {
                sampledFrame = frame;
                sampledButtons = 0;
                DownButtons = 0;
                HeldButtons = 0;
            }

            int missingButtons = mouseButtonMask & ~sampledButtons & ExtraInput.AllButtons;
            if (missingButtons == 0) return frame;
            ExtraInput.Connect(missingButtons);

            for (int button = 0; missingButtons != 0; button++)
            {
                int bit = 1 << button;

                if ((missingButtons & bit) == 0)
                {
                    continue;
                }

                if (ExtraInput.Pressed(button))
                {
                    DownButtons |= bit;
                }

                if (Input.GetMouseButton(button)
#if RIMWORLD_1_7
                    || (ExtraMouseButtons17.HeldButtons & bit) != 0
#endif
                    )
                {
                    HeldButtons |= bit;
                }

                sampledButtons |= bit;
                missingButtons &= ~bit;
            }

            return frame;
        }
    }

#if RIMWORLD_1_7
    // Older 1.7 builds cleared edges before GUI dispatch. Keep the fallback for short clicks.
    internal static class ExtraMouseClickState17
    {
        private static Waylith.EngineApplication application;
        private static bool enabled;
        private static int pendingDown;
        internal static int DownButtons { get; private set; }

        internal static void Initialize(Harmony harmony)
        {
            MethodInfo queue = null, focus = null;
            try
            {
                Type runtime = typeof(UnityEngine.InputSystem.InputSystem).Assembly.GetType(
                    "UnityEngine.InputSystem.InputRuntime", true);
                queue = AccessTools.DeclaredMethod(runtime, "QueueMouseButton")
                    ?? throw new MissingMethodException(runtime.FullName, "QueueMouseButton");
                Type windowBase = typeof(IWindow).Assembly.GetType("Waylith.Windowing.Core.WindowBase", true);
                focus = AccessTools.DeclaredMethod(windowBase, "ReportFocus")
                    ?? throw new MissingMethodException(windowBase.FullName, "ReportFocus");
                harmony.Patch(queue,
                    prefix: new HarmonyMethod(typeof(ExtraMouseClickState17), nameof(BeforeMouseButton)),
                    postfix: new HarmonyMethod(typeof(ExtraMouseClickState17), nameof(AfterMouseButton)));
                harmony.Patch(focus, postfix: new HarmonyMethod(typeof(ExtraMouseClickState17), nameof(OnFocus)));
                enabled = true;
                EnsureConnected();
            }
            catch (Exception exception)
            {
                if (queue != null)
                {
                    try
                    {
                        harmony.Unpatch(queue, AccessTools.Method(typeof(ExtraMouseClickState17), nameof(BeforeMouseButton)));
                        harmony.Unpatch(queue, AccessTools.Method(typeof(ExtraMouseClickState17), nameof(AfterMouseButton)));
                    }
                    catch { }
                }
                if (focus != null)
                {
                    try { harmony.Unpatch(focus, AccessTools.Method(typeof(ExtraMouseClickState17), nameof(OnFocus))); }
                    catch { }
                }
                if (application != null) application.PrePollEvents -= BeginFrame;
                enabled = false;
                ResetState();
                Log.Warning("[Extra Mouse Keybinds] Side-button click capture is unavailable: " + exception.Message);
            }
        }

        internal static void EnsureConnected()
        {
            if (!enabled) return;
            Waylith.EngineApplication current = Waylith.EngineApplication.Instance;
            if (ReferenceEquals(application, current)) return;
            if (application != null) application.PrePollEvents -= BeginFrame;
            application = current;
            if (application != null) application.PrePollEvents += BeginFrame;
            ResetState();
        }

        private static void BeforeMouseButton(int buttonIndex, bool isPressed, out bool __state)
        {
            __state = (buttonIndex == 3 || buttonIndex == 4) && isPressed &&
                !Input.GetMouseButton(buttonIndex);
        }

        private static void AfterMouseButton(int buttonIndex, bool __state)
        {
            if (__state && Input.GetMouseButton(buttonIndex)) pendingDown |= 1 << buttonIndex;
        }

        private static void BeginFrame(Waylith.EngineApplication app)
        {
            if (app.Window == null || app.Window.IsDisposed || !app.Window.IsFocused)
            {
                ResetState();
                return;
            }
            PublishPending();
        }

        internal static void PublishPending()
        {
            // Platform.PumpEvents runs before PrePollEvents; publish those edges through GUI drawing.
            DownButtons = pendingDown;
            pendingDown = 0;
            ExtraMouseInputState.Invalidate();
        }

        internal static void ResetState()
        {
            pendingDown = DownButtons = 0;
            ExtraMouseInputState.Invalidate();
        }

        private static void OnFocus(object __instance, bool isFocused)
        {
            if (!isFocused && ReferenceEquals(__instance, application?.Window)) ResetState();
        }
    }

    // WindowInputBridge only forwards buttons 0-4 even on builds with seven internal controls.
    internal static class ExtraMouseButtons17
    {
        private static Waylith.EngineApplication application;
        private static IWindow window;
        private static IntPtr windowHandle;
        private static IntPtr ownedWindow;
        private static object registrationOwner;
        private static FieldInfo engineOwnsRegistration;
        private static bool enabled;
        private static bool requested;
        private static bool warned;
        private static bool registrationPending;
        private static int pendingDown;
        private static long nextMaintenance;
        private static readonly Dictionary<IntPtr, int> heldByDevice = new Dictionary<IntPtr, int>();
        private static readonly List<IntPtr> removedDevices = new List<IntPtr>();
        internal static int DownButtons { get; private set; }
        internal static int HeldButtons { get; private set; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputDevice
        {
            public ushort UsagePage;
            public ushort Usage;
            public uint Flags;
            public IntPtr Target;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRegisteredRawInputDevices(
            [Out] RawInputDevice[] devices, ref uint count, uint size);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(ref RawInputDevice device, uint count, uint size);

        [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", SetLastError = true)]
        private static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, IntPtr data, ref uint size);

        internal static void Initialize(Harmony harmony)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return;
            }

            var patched = new List<KeyValuePair<MethodBase, MethodInfo>>();
            try
            {
                Assembly backend = typeof(IWindow).Assembly;
                Type nativeWindow = backend.GetType("Waylith.Windowing.Backends.Win32.Win32Window", true);
                Type windowBase = backend.GetType("Waylith.Windowing.Core.WindowBase", true);
                engineOwnsRegistration = AccessTools.Field(nativeWindow, "_rawRegistered")
                    ?? throw new MissingFieldException(nativeWindow.FullName, "_rawRegistered");
                Patch(harmony, patched, nativeWindow, "OnRawInput", nameof(TranspileRawInput), true);
                Patch(harmony, patched, windowBase, "ReportFocus", nameof(OnFocus));
                Patch(harmony, patched, nativeWindow, "UpdateConstraint", nameof(OnConstraintUpdated));
                Patch(harmony, patched, nativeWindow, "ReleaseNative", nameof(OnWindowClosing));
                enabled = true;
                // Mod construction can run off the platform thread. Native access waits for PrePollEvents.
                ConnectApplication();
            }
            catch (Exception exception)
            {
                foreach (KeyValuePair<MethodBase, MethodInfo> patch in patched)
                {
                    try { harmony.Unpatch(patch.Key, patch.Value); }
                    catch { /* A native adapter failure must not interrupt the remaining mod. */ }
                }
                Disable(exception);
            }
        }

        private static void Patch(Harmony harmony, List<KeyValuePair<MethodBase, MethodInfo>> patched, Type type,
            string target, string patch, bool transpiler = false, bool prefix = false)
        {
            MethodInfo method = AccessTools.DeclaredMethod(type, target)
                ?? throw new MissingMethodException(type.FullName, target);
            MethodInfo hookMethod = AccessTools.Method(typeof(ExtraMouseButtons17), patch);
            var hook = new HarmonyMethod(hookMethod);
            patched.Add(new KeyValuePair<MethodBase, MethodInfo>(method, hookMethod));
            harmony.Patch(method, prefix: prefix ? hook : null,
                postfix: !prefix && !transpiler ? hook : null, transpiler: transpiler ? hook : null);
        }

        internal static void EnsureConnected()
        {
            if (!enabled)
            {
                return;
            }
            requested = true;
            ConnectApplication();
        }

        private static void ConnectApplication()
        {
            Waylith.EngineApplication current = Waylith.EngineApplication.Instance;
            if (!ReferenceEquals(application, current))
            {
                if (application != null)
                {
                    application.PrePollEvents -= BeginFrame;
                }
                application = current;
                if (application != null)
                {
                    application.PrePollEvents += BeginFrame;
                }
            }
        }

        private static void BeginFrame(Waylith.EngineApplication app)
        {
            if (!requested)
            {
                return;
            }
            PublishPending();
            try
            {
                IWindow current = app.Window;
                if (!ReferenceEquals(window, current))
                {
                    ReleaseRegistration();
                    window = current;
                    windowHandle = IntPtr.Zero;
                    ResetState();
                    registrationPending = true;
                }
                if (window == null || window.IsDisposed)
                {
                    return;
                }
                if (!window.IsFocused)
                {
                    ResetState();
                    return;
                }
                if (windowHandle == IntPtr.Zero && window.NativeHandle is Win32WindowHandle native)
                {
                    windowHandle = native.Hwnd;
                }
                long now = Environment.TickCount64;
                if (registrationPending || now >= nextMaintenance)
                {
                    registrationPending = false;
                    nextMaintenance = now + 1000;
                    MaintainRegistration();
                    RemoveDisconnectedDevices();
                }
            }
            catch (Exception exception)
            {
                Disable(exception);
            }
        }

        private static bool ReadRegistration(out RawInputDevice registration)
        {
            registration = default;
            uint size = (uint)Marshal.SizeOf<RawInputDevice>();
            uint count = 0;
            if (GetRegisteredRawInputDevices(null, ref count, size) == uint.MaxValue &&
                Marshal.GetLastWin32Error() != 122)
            {
                throw new InvalidOperationException("Could not inspect raw mouse registration.");
            }
            if (count == 0)
            {
                return false;
            }
            var devices = new RawInputDevice[count];
            uint read = GetRegisteredRawInputDevices(devices, ref count, size);
            if (read == uint.MaxValue)
            {
                throw new InvalidOperationException("Raw mouse registration changed while inspecting it.");
            }
            for (int i = 0; i < read; i++)
            {
                if (devices[i].UsagePage == 1 && devices[i].Usage == 2)
                {
                    registration = devices[i];
                    return true;
                }
            }
            // A whole-page registration also owns mouse reception; do not silently override it.
            for (int i = 0; i < read; i++)
            {
                if (devices[i].UsagePage == 1 && devices[i].Usage == 0 && (devices[i].Flags & 0x20) != 0)
                {
                    registration = devices[i];
                    return true;
                }
            }
            return false;
        }

        private static void MaintainRegistration()
        {
            // Registration is process-wide: never replace the game's or another mod's receiver/flags.
            if (ReadRegistration(out RawInputDevice current))
            {
                if (ownedWindow != IntPtr.Zero &&
                    (current.Target != ownedWindow || current.Flags != 0) &&
                    !(bool)engineOwnsRegistration.GetValue(registrationOwner))
                {
                    ownedWindow = IntPtr.Zero;
                    registrationOwner = null;
                }
                if ((current.Target != IntPtr.Zero && current.Target != windowHandle) ||
                    (current.Flags & 0x30) == 0x10)
                {
                    // Releases now go elsewhere; never retain a button whose release we cannot see.
                    ResetState();
                }
                return;
            }
            if (windowHandle == IntPtr.Zero)
            {
                return;
            }
            // A missing receiver may have lost a release before we could reconnect.
            ResetState();
            var device = new RawInputDevice { UsagePage = 1, Usage = 2, Target = windowHandle };
            if (!RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<RawInputDevice>()))
            {
                throw new InvalidOperationException("Could not register foreground raw mouse input.");
            }
            ownedWindow = windowHandle;
            registrationOwner = window;
        }

        private static void ReleaseRegistration()
        {
            if (ownedWindow == IntPtr.Zero)
            {
                return;
            }
            // A locked cursor temporarily borrows/replaces our registration. Let the engine restore it first.
            if (registrationOwner != null && (bool)engineOwnsRegistration.GetValue(registrationOwner))
            {
                return;
            }
            if (ReadRegistration(out RawInputDevice current) &&
                current.Target == ownedWindow && current.Flags == 0)
            {
                var remove = new RawInputDevice { UsagePage = 1, Usage = 2, Flags = 1 };
                RegisterRawInputDevices(ref remove, 1, (uint)Marshal.SizeOf<RawInputDevice>());
            }
            ownedWindow = IntPtr.Zero;
            registrationOwner = null;
        }

        internal static void ObserveRawMouse(object source, IntPtr device, uint flags, uint rawButtons)
        {
            if (enabled && ReferenceEquals(source, window) && window.IsFocused)
            {
                ApplyRawButtons(device, flags, rawButtons);
            }
        }

        internal static void ApplyRawButtons(IntPtr device, uint flags, uint rawButtons)
        {
            // Attribute-change packets contain no button state. ulButtons is NOT a button bitmap.
            if ((flags & 4) != 0)
            {
                return;
            }
            int next = (int)rawButtons & ExtraInput.NativeButtons;
            if (next == 0 && HeldButtons == 0)
            {
                return;
            }
            heldByDevice.TryGetValue(device, out int previous);
            if (next == previous)
            {
                return;
            }
            pendingDown |= next & ~HeldButtons;
            if (next == 0)
            {
                heldByDevice.Remove(device);
            }
            else
            {
                heldByDevice[device] = next;
            }
            RecalculateHeld();
            ExtraMouseInputState.Invalidate();
        }

        private static void RecalculateHeld()
        {
            HeldButtons = 0;
            foreach (int buttons in heldByDevice.Values)
            {
                HeldButtons |= buttons;
            }
        }

        private static void RemoveDisconnectedDevices()
        {
            removedDevices.Clear();
            foreach (IntPtr device in heldByDevice.Keys)
            {
                uint size = 0;
                if (device != IntPtr.Zero &&
                    GetRawInputDeviceInfo(device, 0x20000007, IntPtr.Zero, ref size) == uint.MaxValue)
                {
                    removedDevices.Add(device);
                }
            }
            foreach (IntPtr device in removedDevices)
            {
                heldByDevice.Remove(device);
            }
            if (removedDevices.Count != 0)
            {
                RecalculateHeld();
                ExtraMouseInputState.Invalidate();
            }
        }

        internal static void ResetState()
        {
            heldByDevice.Clear();
            pendingDown = 0;
            DownButtons = HeldButtons = 0;
            ExtraMouseInputState.Invalidate();
        }

        internal static void PublishPending()
        {
            DownButtons = pendingDown;
            pendingDown = 0;
            ExtraMouseInputState.Invalidate();
        }

        private static void OnFocus(object __instance, bool isFocused)
        {
            if (ReferenceEquals(__instance, window))
            {
                if (!isFocused)
                {
                    ResetState();
                }
                registrationPending = true;
            }
        }

        private static void OnConstraintUpdated(object __instance)
        {
            if (!enabled && ReferenceEquals(__instance, registrationOwner))
            {
                try { ReleaseRegistration(); }
                catch (Exception exception) { Disable(exception); }
            }
            if (ReferenceEquals(__instance, window))
            {
                registrationPending = true;
            }
        }

        private static void OnWindowClosing(object __instance)
        {
            if (ReferenceEquals(__instance, registrationOwner))
            {
                try
                {
                    ReleaseRegistration();
                }
                catch (Exception exception)
                {
                    Disable(exception);
                }
            }
            if (ReferenceEquals(__instance, window))
            {
                window = null;
                windowHandle = IntPtr.Zero;
                ResetState();
            }
        }

        private static void Disable(Exception exception)
        {
            enabled = false;
            if (application != null)
            {
                application.PrePollEvents -= BeginFrame;
            }
            try { ReleaseRegistration(); }
            catch { /* Keep the original failure; never replace someone else's registration. */ }
            ResetState();
            if (!warned)
            {
                warned = true;
                Log.Warning("[Extra Mouse Keybinds] Native Mouse5/6 input is unavailable: " + exception.Message);
            }
        }

        private static IEnumerable<CodeInstruction> TranspileRawInput(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var code = new List<CodeInstruction>(instructions);
            IList<LocalVariableInfo> locals = __originalMethod.GetMethodBody().LocalVariables;
            int raw = -1, mouse = -1;
            for (int i = 0; i < locals.Count; i++)
            {
                Type type = locals[i].LocalType;
                if (type.FullName == "Waylith.Windowing.Backends.Win32.Interop.RAWINPUT") raw = i;
                if (type.IsByRef && type.GetElementType().FullName ==
                    "Waylith.Windowing.Backends.Win32.Interop.RAWMOUSE") mouse = i;
            }
            if (raw < 0 || mouse < 0)
            {
                throw new InvalidOperationException("The game's raw mouse input layout has changed.");
            }
            FieldInfo header = AccessTools.Field(locals[raw].LocalType, "header");
            FieldInfo device = AccessTools.Field(header.FieldType, "hDevice");
            FieldInfo value = AccessTools.Field(device.FieldType, "Value");
            Type mouseType = locals[mouse].LocalType.GetElementType();
            FieldInfo flags = AccessTools.Field(mouseType, "usFlags");
            FieldInfo buttons = AccessTools.Field(mouseType, "ulRawButtons");
            if (value == null || flags == null || buttons == null)
            {
                throw new InvalidOperationException("The game's raw mouse fields have changed.");
            }
            int index = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (StoredLocal(code[i]) != mouse) continue;
                if (index >= 0) throw new InvalidOperationException("Ambiguous raw mouse input entry.");
                index = i;
            }
            if (index < 0) throw new InvalidOperationException("Raw mouse input entry was not found.");
            // Copy numeric fields from the existing successful read, before zero movement can return.
            code.InsertRange(index + 1, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldloca, (short)raw),
                new CodeInstruction(OpCodes.Ldflda, header),
                new CodeInstruction(OpCodes.Ldflda, device),
                new CodeInstruction(OpCodes.Ldfld, value),
                new CodeInstruction(OpCodes.Conv_I),
                new CodeInstruction(OpCodes.Ldloc, (short)mouse),
                new CodeInstruction(OpCodes.Ldfld, flags),
                new CodeInstruction(OpCodes.Ldloc, (short)mouse),
                new CodeInstruction(OpCodes.Ldfld, buttons),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ExtraMouseButtons17), nameof(ObserveRawMouse)))
            });
            return code;
        }

        private static int StoredLocal(CodeInstruction instruction)
        {
            if (instruction.opcode == OpCodes.Stloc_0) return 0;
            if (instruction.opcode == OpCodes.Stloc_1) return 1;
            if (instruction.opcode == OpCodes.Stloc_2) return 2;
            if (instruction.opcode == OpCodes.Stloc_3) return 3;
            if (instruction.opcode != OpCodes.Stloc && instruction.opcode != OpCodes.Stloc_S) return -1;
            if (instruction.operand is LocalBuilder local) return local.LocalIndex;
            return Convert.ToInt32(instruction.operand);
        }
    }
#endif

    public class ExtraMouseKeybindsMod : Mod
    {
        public static ExtraMouseKeybindsSettings Settings;

        private readonly Listing_Standard settingsListing = new Listing_Standard { maxOneColumn = true };
        private Vector2 settingsScrollPosition;
        private Vector2 settingsViewportSize = new Vector2(-1f, -1f);
        private object settingsLayoutLanguage;
        private float settingsContentWidth;
        private float settingsContentHeight;
        private float settingsResetWidth;
        private bool settingsNeedScroll;

        private static readonly Dictionary<int, float> mouseNextRepeatTime = new Dictionary<int, float>();

        private const float FallbackInitialRepeatDelaySeconds = 0.5f;
        private const float FallbackRepeatIntervalSeconds = 0.05f;
        private static float initialRepeatDelaySeconds = FallbackInitialRepeatDelaySeconds;
        private static float repeatIntervalSeconds = FallbackRepeatIntervalSeconds;

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetKeyboardParameter(uint action, uint parameter, out uint value, uint flags);

        public static void RefreshKeyboardRepeatSettings()
        {
            initialRepeatDelaySeconds = FallbackInitialRepeatDelaySeconds;
            repeatIntervalSeconds = FallbackRepeatIntervalSeconds;

            if (Application.platform != RuntimePlatform.WindowsPlayer &&
                Application.platform != RuntimePlatform.WindowsEditor)
            {
                return;
            }

            try
            {
                const uint GetKeyboardDelay = 0x0016;
                const uint GetKeyboardSpeed = 0x000A;

                if (GetKeyboardParameter(GetKeyboardDelay, 0, out uint delay, 0) && delay <= 3 &&
                    GetKeyboardParameter(GetKeyboardSpeed, 0, out uint speed, 0) && speed <= 31)
                {
                    initialRepeatDelaySeconds = (delay + 1) * 0.25f;
                    // Windows exposes a scaled speed setting, not an exact hardware interval.
                    repeatIntervalSeconds = 1f / (2.5f + speed * (27.5f / 31f));
                }
            }
            catch (DllNotFoundException)
            {
                // Other platforms or unavailable native APIs retain the previous defaults.
            }
            catch (EntryPointNotFoundException)
            {
            }
        }

        public ExtraMouseKeybindsMod(ModContentPack content) : base(content)
        {
            Settings = GetSettings<ExtraMouseKeybindsSettings>();
            RefreshKeyboardRepeatSettings();
            var harmony = new Harmony("KRWF.extramousekeybinds");
            harmony.PatchAll(typeof(ExtraMouseKeybindsMod).Assembly);
#if RIMWORLD_1_7
            ExtraMouseClickState17.Initialize(harmony);
            ExtraMouseButtons17.Initialize(harmony);
#endif
        }

        private static void CheckboxLeft(Listing_Standard listing, int button, ref bool value)
        {
            string label = ExtraMouseSettingsLayout.ButtonLabel(button);
            float rowHeight = ExtraMouseSettingsLayout.CheckboxRowHeight(label, listing.ColumnWidth);
            Rect row = listing.GetRect(rowHeight);

            const float offset = ExtraMouseSettingsLayout.CheckboxLabelOffset;
            Rect labelRect = new Rect(row.x + offset, row.y, row.width - offset, row.height);

            Widgets.CheckboxDraw(
                row.x,
                row.y,
                value,
                disabled: false
            );

            Widgets.Label(labelRect, label);

            if (Widgets.ButtonInvisible(row))
            {
                value = !value;

                if (value)
                    SoundDefOf.Checkbox_TurnedOn.PlayOneShotOnCamera();
                else
                    SoundDefOf.Checkbox_TurnedOff.PlayOneShotOnCamera();
            }
        }

        private bool ResetButton(Listing_Standard listing)
        {
            listing.Gap(ExtraMouseSettingsLayout.ResetSpacing);
            Rect rect = listing.GetRect(ExtraMouseSettingsLayout.ResetHeight);
            rect.width = settingsResetWidth;
            return Widgets.ButtonText(rect, "Reset".Translate());
        }

        public static bool ShouldIgnoreTabClose(int button)
        {
            ExtraMouseKeybindsSettings s = ExtraMouseKeybindsMod.Settings;

            switch (button)
            {
                case 2: return true;
                case 3: return s?.closeTabMouse3 ?? false;
                case 4: return s?.closeTabMouse4 ?? false;
                case 5: return s?.closeTabMouse5 ?? false;
                case 6: return s?.closeTabMouse6 ?? false;
                default: return false;
            }
        }

        public static bool MouseButtonInputActive(int button)
        {
            if (button < 0 || button > 6)
            {
                return false;
            }

            int bit = 1 << button;
            ExtraMouseInputState.Refresh(bit);
            return MouseButtonInputActive(
                button,
                (ExtraMouseInputState.DownButtons & bit) != 0,
                (ExtraMouseInputState.HeldButtons & bit) != 0
            );
        }

        internal static void ClearMouseRepeatState()
        {
            if (mouseNextRepeatTime.Count != 0)
            {
                mouseNextRepeatTime.Clear();
            }
        }

        internal static void PruneMouseRepeatState(int mouseButtonMask)
        {
            for (int button = 3; button <= 6; button++)
            {
                if ((mouseButtonMask & (1 << button)) == 0)
                {
                    mouseNextRepeatTime.Remove(button);
                }
            }
        }

        internal static bool MouseButtonInputActive(int button, bool pressed, bool held)
        {
            ExtraMouseKeybindsSettings s = ExtraMouseKeybindsMod.Settings;

            bool hold =
                button == 3 ? s?.holdMouse3 ?? false :
                button == 4 ? s?.holdMouse4 ?? false :
                button == 5 ? s?.holdMouse5 ?? false :
                button == 6 ? s?.holdMouse6 ?? false :
                false;

            if (!hold)
            {
                mouseNextRepeatTime.Remove(button);
                return pressed;
            }

            if (pressed)
            {
                mouseNextRepeatTime[button] = Time.unscaledTime + initialRepeatDelaySeconds;
                return true;
            }

            if (!held)
            {
                mouseNextRepeatTime.Remove(button);
                return false;
            }

            if (!mouseNextRepeatTime.TryGetValue(button, out float nextRepeatTime))
            {
                mouseNextRepeatTime[button] = Time.unscaledTime + initialRepeatDelaySeconds;
                return false;
            }

            float now = Time.unscaledTime;

            if (now < nextRepeatTime)
            {
                return false;
            }

            do
            {
                nextRepeatTime += repeatIntervalSeconds;
            }
            while (nextRepeatTime <= now);

            mouseNextRepeatTime[button] = nextRepeatTime;
            return true;
        }

        private void DrawDivider(Listing_Standard listing)
        {
            listing.Gap(4f);
            Rect rect = listing.GetRect(1f);
            Widgets.DrawLineHorizontal(rect.x, rect.y, rect.width);
            listing.Gap(4f);
        }

        public override string SettingsCategory()
        {
            return "KRWF_EMK_SettingsCategory".Translate();
        }

        public override void DoSettingsWindowContents(Rect inRect)
        {
            UpdateSettingsLayout(inRect);
            Listing_Standard listing = settingsListing;
            Rect contentRect = new Rect(0f, 0f, settingsContentWidth, settingsContentHeight);
            if (settingsNeedScroll)
            {
                Widgets.BeginScrollView(inRect, ref settingsScrollPosition, contentRect);
                listing.Begin(contentRect);
            }
            else
            {
                settingsScrollPosition = Vector2.zero;
                listing.Begin(inRect);
            }

            listing.Label("KRWF_EMK_CameraDollyButtons".Translate());

            CheckboxLeft(listing, 0, ref Settings.dollyMouse0);
            CheckboxLeft(listing, 1, ref Settings.dollyMouse1);
            CheckboxLeft(listing, 2, ref Settings.dollyMouse2);
            CheckboxLeft(listing, 3, ref Settings.dollyMouse3);
            CheckboxLeft(listing, 4, ref Settings.dollyMouse4);
            CheckboxLeft(listing, 5, ref Settings.dollyMouse5);
            CheckboxLeft(listing, 6, ref Settings.dollyMouse6);

            if (ResetButton(listing))
            {
                Settings.dollyMouse0 = false;
                Settings.dollyMouse1 = false;
                Settings.dollyMouse2 = true;
                Settings.dollyMouse3 = true;
                Settings.dollyMouse4 = true;
                Settings.dollyMouse5 = false;
                Settings.dollyMouse6 = false;

                Settings.Write();
            }

            DrawDivider(listing);

            listing.Label("KRWF_EMK_CameraDollyKeys".Translate());
            Rect keyRow = listing.GetRect(ExtraMouseSettingsLayout.BindingRowHeight);
            float keyWidth = Mathf.Min(
                ExtraMouseSettingsLayout.GetBindingWidth(),
                Mathf.Max(1f, (keyRow.width - ExtraMouseSettingsLayout.BindingGap) / 2f));
            Rect keyA = new Rect(keyRow.x, keyRow.y + 3f, keyWidth, ExtraMouseSettingsLayout.BindingHeight);
            Rect keyB = new Rect(keyA.xMax + ExtraMouseSettingsLayout.BindingGap, keyA.y, keyWidth, keyA.height);
            DrawDollyKeyButton(keyA, true);
            DrawDollyKeyButton(keyB, false);

            if (ResetButton(listing))
            {
                Settings.dollyKeyA = KeyCode.None;
                Settings.dollyKeyB = KeyCode.None;
                Settings.dollyModifierA = ExtraModifier.Default;
                Settings.dollyModifierB = ExtraModifier.Default;
                Settings.Write();
                ExtraMouseSettingsLayout.ResizeOpenWindow(this);
            }

            DrawDivider(listing);

            listing.Label("KRWF_EMK_DisableTabClosing".Translate());

            CheckboxLeft(listing, 3, ref Settings.closeTabMouse3);
            CheckboxLeft(listing, 4, ref Settings.closeTabMouse4);
            CheckboxLeft(listing, 5, ref Settings.closeTabMouse5);
            CheckboxLeft(listing, 6, ref Settings.closeTabMouse6);

            if (ResetButton(listing))
            {
                Settings.closeTabMouse3 = false;
                Settings.closeTabMouse4 = false;
                Settings.closeTabMouse5 = false;
                Settings.closeTabMouse6 = false;

                Settings.Write();
            }

            DrawDivider(listing);

            listing.Label("KRWF_EMK_HoldInputMode".Translate());

            CheckboxLeft(listing, 3, ref Settings.holdMouse3);
            CheckboxLeft(listing, 4, ref Settings.holdMouse4);
            CheckboxLeft(listing, 5, ref Settings.holdMouse5);
            CheckboxLeft(listing, 6, ref Settings.holdMouse6);

            if (ResetButton(listing))
            {
                Settings.holdMouse3 = false;
                Settings.holdMouse4 = false;
                Settings.holdMouse5 = false;
                Settings.holdMouse6 = false;

                Settings.Write();
            }

            listing.End();
            if (settingsNeedScroll)
            {
                Widgets.EndScrollView();
            }
        }

        private void UpdateSettingsLayout(Rect inRect)
        {
            Vector2 viewportSize = new Vector2(inRect.width, inRect.height);
            object language = LanguageDatabase.activeLanguage;
            if (settingsViewportSize == viewportSize && ReferenceEquals(settingsLayoutLanguage, language))
            {
                return;
            }

            settingsViewportSize = viewportSize;
            settingsLayoutLanguage = language;
            settingsContentWidth = Mathf.Max(1f, inRect.width);
            settingsContentHeight = ExtraMouseSettingsLayout.GetContentHeight(settingsContentWidth);
            settingsNeedScroll = settingsContentHeight > inRect.height;
            if (settingsNeedScroll)
            {
                settingsContentWidth = Mathf.Max(1f, inRect.width - ExtraMouseSettingsLayout.ScrollbarWidth);
                settingsContentHeight = ExtraMouseSettingsLayout.GetContentHeight(settingsContentWidth);
            }

            settingsResetWidth = Mathf.Min(settingsContentWidth, ExtraMouseSettingsLayout.GetResetWidth());
            settingsScrollPosition.y = Mathf.Clamp(
                settingsScrollPosition.y, 0f, Mathf.Max(0f, settingsContentHeight - inRect.height));
        }

        private void DrawDollyKeyButton(Rect rect, bool primary)
        {
            KeyCode key = primary ? Settings.dollyKeyA : Settings.dollyKeyB;
            ExtraModifier modifier = primary ? Settings.dollyModifierA : Settings.dollyModifierB;
            TooltipHandler.TipRegionByKey(rect, "BindingButtonToolTip");
            string label = Patch_Dialog_KeyBindings_DrawKeyEntry_Label.FormatWithModifier(key.ToStringReadable(), modifier);
            if (!Widgets.ButtonText(rect, label))
            {
                return;
            }

            if (Event.current.button == 1)
            {
                Find.WindowStack.Add(new FloatMenu(new List<FloatMenuOption>
                {
                    new FloatMenuOption("ResetBinding".Translate(), () => SetDollyKey(primary, KeyCode.None)),
                    new FloatMenuOption("ClearBinding".Translate(), () => SetDollyKey(primary, KeyCode.None))
                }));
            }
            else
            {
                Find.WindowStack.Add(new Dialog_CameraDollyKey(
                    (keyCode, selectedModifier) => SetDollyKey(primary, keyCode, selectedModifier), modifier));
            }
        }

        private void SetDollyKey(bool primary, KeyCode key, ExtraModifier modifier = ExtraModifier.Default)
        {
            modifier = key == KeyCode.None ? ExtraModifier.Default :
                modifier & ExtraInput.Modifiers &
                ~ExtraInput.KeyModifier(key);
            if (primary)
            {
                Settings.dollyKeyA = key;
                Settings.dollyModifierA = modifier;
            }
            else
            {
                Settings.dollyKeyB = key;
                Settings.dollyModifierB = modifier;
            }

            Settings.Write();
            ExtraMouseSettingsLayout.ResizeOpenWindow(this);
        }
    }

    [HarmonyPatch(typeof(Dialog_DefineBinding), nameof(Dialog_DefineBinding.DoWindowContents))]
    public static class Patch_DialogDefineBinding_DoWindowContents
    {

        private static readonly AccessTools.FieldRef<Dialog_DefineBinding, KeyPrefsData> KeyPrefsDataRef =
            AccessTools.FieldRefAccess<Dialog_DefineBinding, KeyPrefsData>("keyPrefsData");

        private static readonly AccessTools.FieldRef<Dialog_DefineBinding, KeyBindingDef> KeyDefRef =
            AccessTools.FieldRefAccess<Dialog_DefineBinding, KeyBindingDef>("keyDef");

        private static readonly AccessTools.FieldRef<Dialog_DefineBinding, KeyPrefs.BindingSlot> SlotRef =
            AccessTools.FieldRefAccess<Dialog_DefineBinding, KeyPrefs.BindingSlot>("slot");

#if RIMWORLD_1_7
        private static readonly AccessTools.FieldRef<Dialog_DefineBinding, int> OpenFrameRef =
            AccessTools.DeclaredField(typeof(Dialog_DefineBinding), "openFrame")?.FieldType == typeof(int)
                ? AccessTools.FieldRefAccess<Dialog_DefineBinding, int>("openFrame") : null;
#endif
        private static readonly Func<KeyPrefsData, KeyBindingDef, KeyCode, IEnumerable<KeyBindingDef>> Conflicts =
            AccessTools.MethodDelegate<Func<KeyPrefsData, KeyBindingDef, KeyCode, IEnumerable<KeyBindingDef>>>(
                AccessTools.Method(typeof(KeyPrefsData), "ConflictingBindings",
                    new[] { typeof(KeyBindingDef), typeof(KeyCode) }));

        private static void EraseConflictingBinding(
            KeyPrefsData keyPrefsData,
            KeyBindingDef newDef,
            KeyPrefs.BindingSlot newSlot,
            KeyCode newKey,
            ExtraModifier newModifier)
        {
            // Vanilla excludes the current definition, so also check its opposite slot.
            KeyPrefs.BindingSlot other = newSlot == KeyPrefs.BindingSlot.A ? KeyPrefs.BindingSlot.B : KeyPrefs.BindingSlot.A;
            EraseConflictingSlot(keyPrefsData, newDef, other, newKey, newModifier);
            foreach (KeyBindingDef oldDef in Conflicts(keyPrefsData, newDef, newKey))
            {
                EraseConflictingSlot(keyPrefsData, oldDef, KeyPrefs.BindingSlot.A, newKey, newModifier);
                EraseConflictingSlot(keyPrefsData, oldDef, KeyPrefs.BindingSlot.B, newKey, newModifier);
            }
        }
                
        private static void EraseConflictingSlot(
            KeyPrefsData keyPrefsData,
            KeyBindingDef oldDef,
            KeyPrefs.BindingSlot oldSlot,
            KeyCode newKey,
            ExtraModifier newModifier)
        {
            KeyCode oldKey = keyPrefsData.GetBoundKeyCode(oldDef, oldSlot);

            if (oldKey != newKey)
            {
                return;
            }

            ExtraModifier oldModifier = ExtraBindingModifierState.Get(oldDef, oldSlot);

            if (oldModifier != newModifier)
            {
                return;
            }

            if (!keyPrefsData.SetBinding(oldDef, oldSlot, KeyCode.None)) return;
            if (!ReferenceEquals(keyPrefsData, ExtraBindingModifierState.EditingData))
                ExtraBindingModifierState.Set(oldDef, oldSlot, ExtraModifier.Default);

            Messages.Message(
                "KeyBindingOverwritten".Translate(oldDef.LabelCap),
                MessageTypeDefOf.TaskCompletion,
                historical: false
            );
        }

        private static int lastBindingHandledFrame = -1;
        private static int selectorClickFrame = -1;
        private static ExtraModifier selectedModifier;
        private static Dialog_DefineBinding currentDialog;

        public static bool Prefix(Dialog_DefineBinding __instance, Rect inRect)
        {
            Event ev = Event.current;
            int frame = Time.frameCount;
            if (!ReferenceEquals(currentDialog, __instance))
            {
                currentDialog = __instance;
                selectedModifier = ExtraModifier.Default;
                selectorClickFrame = lastBindingHandledFrame = -1;
                ExtraInput.Connect(ExtraInput.ExtraButtons);
            }

            if (lastBindingHandledFrame == frame) return false;
            if (ev == null) return true;
            if (ev.type == EventType.KeyDown && ev.keyCode == KeyCode.Escape) return true;

            bool overSelector = GetModifierRect(inRect).Contains(ev.mousePosition);
            if (overSelector && ev.type == EventType.MouseDown)
            {
                // Let the selector in Postfix receive the unconsumed press and release.
                selectorClickFrame = frame;
                return false;
            }

#if RIMWORLD_1_7
            // The game's dialog also polls mouse buttons on Repaint, even after Event.Use().
            if (overSelector && ev.type == EventType.Repaint && Input.GetMouseButtonDown(0))
                selectorClickFrame = frame;

            // Earlier 1.7 builds lack the vanilla capture helper and need the direct input path.
            if (Patch_DialogDefineBinding_Apply.ApplyMethod != null &&
                (ev.type == EventType.KeyDown || ev.type == EventType.MouseDown)) return true;
            if (OpenFrameRef != null && frame <= OpenFrameRef(__instance)) return true;
#endif
            if (selectorClickFrame == frame) return true;

            KeyCode key = DetectInputKey(ev);
            if (key == KeyCode.None) return true;

            // Extra hardware edges may have no corresponding GUI event. Never consume an unrelated event.
            Bind(__instance, key);
            if (ExtraInput.EventKey(ev) == key) ev.Use();
            return false;
        }

#if RIMWORLD_1_7
        internal static bool AllowVanillaBinding(Dialog_DefineBinding dialog, KeyCode key)
        {
            if (key == KeyCode.Escape || key == KeyCode.None) return true;
            int frame = Time.frameCount;
            if (ReferenceEquals(currentDialog, dialog) &&
                (lastBindingHandledFrame == frame || (selectorClickFrame == frame && ExtraInput.MouseMask(key) != 0)))
                return false;

            KeyPrefsData data = KeyPrefsDataRef(dialog);
            KeyBindingDef def = KeyDefRef(dialog);
            KeyPrefs.BindingSlot other = SlotRef(dialog) == KeyPrefs.BindingSlot.A
                ? KeyPrefs.BindingSlot.B : KeyPrefs.BindingSlot.A;

            // Leave unrelated plain keys to vanilla, even if other shortcuts use modifiers.
            if (selectedModifier == ExtraModifier.Default &&
                data.GetBoundKeyCode(def, other) != key && !HasModifiedConflict(data, def, key))
            {
                lastBindingHandledFrame = frame;
                return true;
            }

            Bind(dialog, key);
            return false;
        }

        private static bool HasModifiedConflict(KeyPrefsData data, KeyBindingDef def, KeyCode key)
        {
            if (!(ExtraBindingModifierState.WorkingModifiers?.Count > 0)) return false;
            foreach (KeyBindingDef conflict in Conflicts(data, def, key))
            {
                if ((data.GetBoundKeyCode(conflict, KeyPrefs.BindingSlot.A) == key &&
                     ExtraBindingModifierState.Get(conflict, KeyPrefs.BindingSlot.A) != ExtraModifier.Default) ||
                    (data.GetBoundKeyCode(conflict, KeyPrefs.BindingSlot.B) == key &&
                     ExtraBindingModifierState.Get(conflict, KeyPrefs.BindingSlot.B) != ExtraModifier.Default))
                    return true;
            }
            return false;
        }
#endif

        private static void Bind(Dialog_DefineBinding dialog, KeyCode key)
        {
            KeyPrefsData data = KeyPrefsDataRef(dialog);
            KeyBindingDef def = KeyDefRef(dialog);
            KeyPrefs.BindingSlot slot = SlotRef(dialog);
            ExtraModifier modifier = selectedModifier & ~ExtraInput.KeyModifier(key);
            if (!data.keyPrefs.ContainsKey(def)) return;

            EraseConflictingBinding(data, def, slot, key, modifier);
            if (!data.SetBinding(def, slot, key)) return;
            ExtraBindingModifierState.Set(def, slot, modifier);
            lastBindingHandledFrame = Time.frameCount;
            selectedModifier = ExtraModifier.Default;
            dialog.Close();
        }

        public static void Postfix(Rect inRect)
        {
            DrawModifierSelector(inRect, ref selectedModifier);
        }

        internal static Rect GetModifierRect(Rect inRect)
        {
            return new Rect(inRect.x + 18f, inRect.yMax - 42f, inRect.width - 36f, 34f);
        }

        internal static void DrawModifierSelector(Rect inRect, ref ExtraModifier selection)
        {
            Rect row = GetModifierRect(inRect);

            float gap = 6f;
            float width = (row.width - gap * 3f) / 4f;

            DrawModifierButton(new Rect(row.x, row.y, width, row.height), ExtraModifier.Default, "Default", ref selection);
            DrawModifierButton(new Rect(row.x + (width + gap), row.y, width, row.height), ExtraModifier.Ctrl, "Ctrl", ref selection);
            DrawModifierButton(new Rect(row.x + (width + gap) * 2f, row.y, width, row.height), ExtraModifier.Alt, "Alt", ref selection);
            DrawModifierButton(new Rect(row.x + (width + gap) * 3f, row.y, width, row.height), ExtraModifier.Shift, "Shift", ref selection);
        }

        private static void DrawModifierButton(Rect rect, ExtraModifier modifier, string label, ref ExtraModifier selection)
        {
            bool selected = modifier == ExtraModifier.Default
                ? selection == ExtraModifier.Default
                : (selection & modifier) != 0;

            string text = selected ? "> " + label + " <" : label;

            if (Verse.Widgets.ButtonText(rect, text))
            {
                if (modifier == ExtraModifier.Default)
                {
                    selection = ExtraModifier.Default;
                }
                else
                {
                    selection ^= modifier;
                }

                if (Event.current != null)
                {
                    Event.current.Use();
                }
            }
        }

        public static string MakeBindingId(KeyBindingDef keyDef, KeyPrefs.BindingSlot slot)
        {
            return keyDef.defName + "|" + slot.ToString();
        }

        private static KeyCode DetectInputKey(Event ev)
        {
            KeyCode key = ExtraInput.EventKey(ev);
            if (key != KeyCode.None)
            {
                return key == KeyCode.Escape || ExtraInput.KeyModifier(key) != ExtraModifier.Default
                    ? KeyCode.None : key;
            }

            // Do not capture the left click that opened the dialog or selected a modifier.
            ExtraInput.Connect(ExtraInput.ExtraButtons);
            for (int i = 1; i <= 6; i++)
            {
                if (ExtraInput.Pressed(i)) return ExtraInput.MouseKey(i);
            }
            return KeyCode.None;
        }
    }

#if RIMWORLD_1_7
    [HarmonyPatch]
    internal static class Patch_DialogDefineBinding_Apply
    {
        internal static readonly MethodInfo ApplyMethod = AccessTools.DeclaredMethod(
            typeof(Dialog_DefineBinding), "ApplyBindingAndClose", new[] { typeof(KeyCode) });

        private static bool Prepare() => ApplyMethod != null;
        private static MethodBase TargetMethod() => ApplyMethod;

        private static bool Prefix(Dialog_DefineBinding __instance, KeyCode __0)
        {
            return Patch_DialogDefineBinding_DoWindowContents.AllowVanillaBinding(__instance, __0);
        }
    }
#endif

    [HarmonyPatch(typeof(KeyBindingDef), "get_KeyDownEvent")]
    public static class Patch_KeyBindingDef_KeyDownEvent
    {
        private static int handledFrame = -1;
        private static readonly HashSet<KeyBindingDef> handledBindings = new HashSet<KeyBindingDef>();

        private static int cachedInputFrame = -1;
        private static bool mouseInputSampled;
        private static int sharedMouseInputs;

        private static bool managedKeyCacheValid;
        private static KeyPrefsData cachedKeyPrefsData;
        private static int managedMouseButtonsMask;
        private static int sharedMouseChordButtonsMask;
        private static readonly int[] sharedMouseChordButtonsByModifier = new int[8];
        private static readonly HashSet<KeyCode> modifierManagedKeys = new HashSet<KeyCode>();
        private static readonly Dictionary<KeyBindingDef, RuntimeBinding> allBindings =
            new Dictionary<KeyBindingDef, RuntimeBinding>();
        private static readonly Dictionary<KeyBindingDef, RuntimeBinding> managedBindings =
            new Dictionary<KeyBindingDef, RuntimeBinding>();

        private struct RuntimeBinding
        {
            public KeyCode keyA;
            public KeyCode keyB;
            public ExtraModifier modifierA;
            public ExtraModifier modifierB;
            public bool customA;
            public bool customB;
        }

        public static void InvalidateManagedKeyCache()
        {
            managedKeyCacheValid = false;
            cachedKeyPrefsData = null;
        }

        private static bool AlreadyHandledThisFrame(KeyBindingDef keyDef)
        {
            if (handledFrame != Time.frameCount)
            {
                handledFrame = Time.frameCount;
                handledBindings.Clear();
            }

            return !handledBindings.Add(keyDef);
        }

        private static bool IsRelevantInputKey(KeyCode keyCode)
        {
            // A base key must be checked even without its modifier, to suppress vanilla's false match.
            return modifierManagedKeys.Contains(keyCode) ||
                   (managedMouseButtonsMask & ExtraInput.MouseMask(keyCode)) != 0;
        }

        public static void Postfix(KeyBindingDef __instance, ref bool __result)
        {
            KeyPrefsData data = KeyPrefs.KeyPrefsData;

            if (data == null)
            {
                return;
            }

            EnsureManagedKeyCache(data);

            Event ev = Event.current;

            // No relevant input: do not look up every individual key binding.
            if (!HasRelevantInput(ev, out KeyCode eventKey) ||
                !managedBindings.TryGetValue(__instance, out RuntimeBinding binding))
            {
                return;
            }

            KeyCode keyA = binding.keyA;
            KeyCode keyB = binding.keyB;

            // A GUI key is valid only for the current event. An unrelated lookup must not
            // keep it alive across Event.Use(). Only physical mouse input is shared.
            int mouse = DetectCurrentKeys();
            bool matchedCustomA = binding.customA &&
                (keyA == eventKey || (mouse & ExtraInput.MouseMask(keyA)) != 0);
            bool matchedCustomB = binding.customB &&
                (keyB == eventKey || (mouse & ExtraInput.MouseMask(keyB)) != 0);

            if (!matchedCustomA && !matchedCustomB)
            {
                return;
            }

            bool customResult = false;
            if (!CustomInputBlocked(ev, keyA, keyB))
            {
                ExtraModifier held = ExtraInput.HeldModifiers();
                customResult = (matchedCustomA && ExtraInput.Matches(keyA, binding.modifierA, held)) ||
                               (matchedCustomB && ExtraInput.Matches(keyB, binding.modifierB, held));
            }

            bool unmanagedVanillaResult =
                __result &&
                VanillaResultCanComeFromUnmanagedSlot(
                    ev,
                    keyA,
                    keyB,
                    binding.customA,
                    binding.customB
                );

            if (customResult && AlreadyHandledThisFrame(__instance))
            {
                customResult = false;
            }

            __result = unmanagedVanillaResult || customResult;
        }

        private static void EnsureManagedKeyCache(KeyPrefsData data)
        {
            if (managedKeyCacheValid && ReferenceEquals(cachedKeyPrefsData, data))
            {
                return;
            }

            managedKeyCacheValid = false;
            cachedKeyPrefsData = data;
            managedMouseButtonsMask = 0;
            sharedMouseChordButtonsMask = 0;
            Array.Clear(sharedMouseChordButtonsByModifier, 0, sharedMouseChordButtonsByModifier.Length);
            modifierManagedKeys.Clear();
            allBindings.Clear();
            managedBindings.Clear();

            foreach (KeyBindingDef keyDef in DefDatabase<KeyBindingDef>.AllDefs)
            {
                if (!data.keyPrefs.TryGetValue(keyDef, out KeyBindingData keyData))
                {
                    continue;
                }

                RuntimeBinding binding = new RuntimeBinding
                {
                    keyA = keyData.keyBindingA,
                    keyB = keyData.keyBindingB,
                    modifierA = GetSavedModifierUncached(keyDef, KeyPrefs.BindingSlot.A),
                    modifierB = GetSavedModifierUncached(keyDef, KeyPrefs.BindingSlot.B)
                };

                allBindings[keyDef] = binding;

                AddModifierManagedKey(binding.keyA, binding.modifierA);
                AddModifierManagedKey(binding.keyB, binding.modifierB);
                AddSharedMouseChord(binding.keyA, binding.modifierA);
                AddSharedMouseChord(binding.keyB, binding.modifierB);
            }

            foreach (KeyValuePair<KeyBindingDef, RuntimeBinding> pair in allBindings)
            {
                RuntimeBinding binding = pair.Value;

                binding.customA = ExtraInput.MouseMask(binding.keyA) != 0 || modifierManagedKeys.Contains(binding.keyA);
                binding.customB = ExtraInput.MouseMask(binding.keyB) != 0 || modifierManagedKeys.Contains(binding.keyB);

                if (binding.customA || binding.customB)
                {
                    managedBindings[pair.Key] = binding;
                    managedMouseButtonsMask |= ExtraInput.MouseMask(binding.keyA) |
                                               ExtraInput.MouseMask(binding.keyB);
                }
            }

            ExtraMouseKeybindsMod.PruneMouseRepeatState(managedMouseButtonsMask);
            sharedMouseInputs = 0;
            mouseInputSampled = false;
            managedKeyCacheValid = true;
        }

        private static void AddModifierManagedKey(KeyCode keyCode, ExtraModifier modifier)
        {
            if (modifier == ExtraModifier.Default || keyCode == KeyCode.None)
            {
                return;
            }

            modifierManagedKeys.Add(keyCode);
        }

        private static void AddSharedMouseChord(KeyCode keyCode, ExtraModifier modifier)
        {
            // Extra buttons already have raw-input polling. Only registered chords extend it to Mouse0-2.
            int buttonMask = ExtraInput.MouseMask(keyCode) & ExtraInput.BasicButtons;
            int modifierIndex = (int)(modifier & ExtraInput.Modifiers);

            if (buttonMask == 0 || modifierIndex == 0)
            {
                return;
            }

            sharedMouseChordButtonsMask |= buttonMask;
            sharedMouseChordButtonsByModifier[modifierIndex] |= buttonMask;
        }

        private static bool HasRelevantInput(Event ev, out KeyCode eventKey)
        {
            int frame = ExtraMouseInputState.Refresh(managedMouseButtonsMask);
            if (cachedInputFrame != frame)
            {
                cachedInputFrame = frame;
                mouseInputSampled = false;
                sharedMouseInputs = 0;
            }

            eventKey = ExtraInput.EventKey(ev);
            if (eventKey != KeyCode.None && !IsRelevantInputKey(eventKey))
                eventKey = KeyCode.None;
            if (eventKey != KeyCode.None || sharedMouseInputs != 0) return true;

            // A held button may not repeat this frame. Do not reopen the gate for each getter.
            if (mouseInputSampled) return false;

            int down = ExtraMouseInputState.DownButtons;
            if ((down & sharedMouseChordButtonsMask) != 0 ||
                ((down | ExtraMouseInputState.HeldButtons) & managedMouseButtonsMask & ExtraInput.ExtraButtons) != 0)
            {
                return true;
            }

            ExtraMouseKeybindsMod.ClearMouseRepeatState();
            mouseInputSampled = true;
            return false;
        }

        private static int DetectCurrentKeys()
        {
            if (mouseInputSampled) return sharedMouseInputs;
            mouseInputSampled = true;

            int down = ExtraMouseInputState.DownButtons;
            int shared = down & sharedMouseChordButtonsMask;
            if (shared != 0)
            {
                // Basic clicks pass through Used only for the exact registered chord.
                shared &= sharedMouseChordButtonsByModifier[(int)ExtraInput.HeldModifiers()];
            }

            for (int button = 3; button <= 6; button++)
            {
                int bit = 1 << button;
                if ((managedMouseButtonsMask & bit) != 0 &&
                    ExtraMouseKeybindsMod.MouseButtonInputActive(button, (down & bit) != 0,
                        (ExtraMouseInputState.HeldButtons & bit) != 0))
                {
                    shared |= bit;
                }
            }
            return sharedMouseInputs = shared;
        }

        private static bool CustomInputBlocked(Event ev, KeyCode keyA, KeyCode keyB)
        {
            if (Find.WindowStack != null && Find.WindowStack.AnySearchWidgetFocused)
            {
                return true;
            }

            return
                ev != null &&
                ev.command &&
                !IsCommandKey(keyA) &&
                !IsCommandKey(keyB);
        }

        private static bool IsCommandKey(KeyCode keyCode)
        {
            return
                keyCode == KeyCode.LeftCommand ||
                keyCode == KeyCode.RightCommand;
        }

        private static bool VanillaResultCanComeFromUnmanagedSlot(
            Event ev,
            KeyCode keyA,
            KeyCode keyB,
            bool customA,
            bool customB)
        {
            if (ev == null || ev.type != EventType.KeyDown || ev.keyCode == KeyCode.None)
            {
                return false;
            }

            return
                (!customA && ev.keyCode == keyA) ||
                (!customB && ev.keyCode == keyB);
        }

        private static ExtraModifier GetSavedModifierUncached(KeyBindingDef keyDef, KeyPrefs.BindingSlot slot)
        {
            return ExtraBindingModifierState.Read(ExtraMouseKeybindsMod.Settings?.bindingModifiers, keyDef, slot);
        }

    }

    [HarmonyPatch(typeof(KeyPrefsData), nameof(KeyPrefsData.SetBinding))]
    internal static class Patch_KeyPrefs_EditingSlot
    {
        private static void Postfix(KeyPrefsData __instance, KeyBindingDef __0, KeyPrefs.BindingSlot __1, bool __result)
        {
            if (!__result) return;
            // Right-click reset/clear also call SetBinding. Only touch the editor's private copy.
            if (ReferenceEquals(__instance, ExtraBindingModifierState.EditingData))
            {
                ExtraBindingModifierState.Set(__0, __1, ExtraModifier.Default);
                return;
            }
            Patch_KeyBindingDef_KeyDownEvent.InvalidateManagedKeyCache();
        }
    }

    [HarmonyPatch]
    public static class Patch_KeyPrefs_InvalidateManagedKeyCache
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(KeyPrefsData), nameof(KeyPrefsData.ResetToDefaults));
            yield return AccessTools.Method(
                typeof(KeyPrefsData),
                nameof(KeyPrefsData.EraseConflictingBindingsForKeyCode)
            );
            yield return AccessTools.Method(
                typeof(KeyPrefsData),
                nameof(KeyPrefsData.AddMissingDefaultBindings)
            );
            yield return AccessTools.Method(typeof(KeyPrefs), nameof(KeyPrefs.Save));
        }

        public static void Postfix()
        {
            Patch_KeyBindingDef_KeyDownEvent.InvalidateManagedKeyCache();
        }
    }

    [HarmonyPatch]
    public static class Patch_CameraDriver_CameraDriverOnGUI
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(CameraDriver), "CameraDriverOnGUI");
            yield return AccessTools.Method(typeof(WorldCameraDriver), "WorldCameraDriverOnGUI");
        }

        // Leave MouseDrag(2) in place so later transpilers can still wrap the vanilla call.
        private static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo mouseDrag = AccessTools.Method(typeof(UnityGUIBugsFixer), "MouseDrag", new[] { typeof(int) });
            int index = codes.FindIndex(c => c.Calls(mouseDrag));
            if (index < 1 || index != codes.FindLastIndex(c => c.Calls(mouseDrag)) ||
                !codes[index - 1].LoadsConstant(2))
            {
                Log.Warning("[Extra Mouse Keybinds] Camera drag unchanged in " + __originalMethod.Name +
                            ". Expected one middle-button drag check.");
                return codes;
            }

            codes.Insert(index + 1, new CodeInstruction(OpCodes.Call,
                AccessTools.Method(typeof(Patch_CameraDriver_CameraDriverOnGUI), nameof(ResolveCameraDrag))));
            return codes;
        }

        private static Vector2 lastMousePosition;
        private static bool initialized;

        public static bool ExtraMouseDrag(int button)
        {
            return ResolveCameraDrag(UnityGUIBugsFixer.MouseDrag(button));
        }

        internal static bool ResolveCameraDrag(bool vanillaDrag)
        {
            ExtraMouseKeybindsSettings s = ExtraMouseKeybindsMod.Settings;
            if (s == null)
            {
                return vanillaDrag && !CapturingBinding();
            }

            // Track movement even if the original check succeeded or a dialog blocks this event.
            Vector2 current = Event.current != null
                ? Event.current.mousePosition
                : (Vector2)Input.mousePosition;
            bool moved = initialized && current != lastMousePosition;
            lastMousePosition = current;
            initialized = true;

            if (vanillaDrag && s.dollyMouse2)
            {
                return !CapturingBinding();
            }
            if (!moved) return false;

            int dollyButtons = s.DollyButtons;
            ExtraMouseInputState.Refresh(dollyButtons);
            bool held = (ExtraMouseInputState.HeldButtons & dollyButtons) != 0 ||
                        ExtraCameraKeyboardInput.IsHeld(s.dollyKeyA, s.dollyKeyB, s.dollyModifierA, s.dollyModifierB);
            return held && !CapturingBinding();
        }

        private static bool CapturingBinding()
        {
            WindowStack windows = Find.WindowStack;
            return windows != null && (windows.WindowOfType<Dialog_DefineBinding>() != null ||
                                       windows.WindowOfType<Dialog_CameraDollyKey>() != null);
        }
    }

    [HarmonyPatch(typeof(Dialog_KeyBindings), "DrawKeyEntry")]
    public static class Patch_Dialog_KeyBindings_DrawKeyEntry_Label
    {
        private static readonly MethodInfo ToStringReadableMethod =
            AccessTools.Method(typeof(GenText), nameof(GenText.ToStringReadable), new[] { typeof(KeyCode) });

        private static readonly MethodInfo FormatBindingLabelMethod =
            AccessTools.Method(typeof(Patch_Dialog_KeyBindings_DrawKeyEntry_Label), nameof(FormatBindingLabel));

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int slotIndex = 0;

            foreach (CodeInstruction instruction in instructions)
            {
                yield return instruction;

                if (instruction.Calls(ToStringReadableMethod))
                {
                    KeyPrefs.BindingSlot slot =
                        slotIndex == 0 ? KeyPrefs.BindingSlot.A : KeyPrefs.BindingSlot.B;

                    yield return new CodeInstruction(OpCodes.Ldarg_1);
                    yield return new CodeInstruction(OpCodes.Ldc_I4, (int)slot);
                    yield return new CodeInstruction(OpCodes.Call, FormatBindingLabelMethod);

                    slotIndex++;
                }
            }
        }

        public static string FormatBindingLabel(string baseText, KeyBindingDef keyDef, KeyPrefs.BindingSlot slot)
        {
            return FormatWithModifier(baseText, ExtraBindingModifierState.Get(keyDef, slot));
        }

        internal static string FormatWithModifier(string baseText, ExtraModifier modifier)
        {
            string prefix = string.Empty;

            if ((modifier & ExtraModifier.Ctrl) != 0)
            {
                prefix += "[C]+";
            }

            if ((modifier & ExtraModifier.Alt) != 0)
            {
                prefix += "[A]+";
            }

            if ((modifier & ExtraModifier.Shift) != 0)
            {
                prefix += "[S]+";
            }

            return prefix + baseText;
        }

    }

    [HarmonyPatch(typeof(GenText), nameof(GenText.ToStringReadable))]
    public static class Patch_GenText_ToStringReadable
    {
        private static readonly string[] MouseNames = { "[m0]", "[m1]", "[m2]", "[m3]", "[m4]", "[m5]", "[m6]" };

        public static void Postfix(KeyCode k, ref string __result)
        {
            int button = (int)k - (int)KeyCode.Mouse0;
            if ((uint)button < MouseNames.Length) __result = MouseNames[button];
        }
    }

    [HarmonyPatch(typeof(Dialog_KeyBindings), nameof(Dialog_KeyBindings.DoWindowContents))]
    public static class Patch_Dialog_KeyBindings_DoWindowContents_ModifierLifecycle
    {
        private static readonly MethodInfo ResetToDefaultsMethod =
            AccessTools.Method(typeof(KeyPrefsData), nameof(KeyPrefsData.ResetToDefaults));

        private static readonly MethodInfo SaveMethod =
            AccessTools.Method(typeof(KeyPrefs), nameof(KeyPrefs.Save));

        private static readonly MethodInfo ClearWorkingMethod =
            AccessTools.Method(typeof(ExtraBindingModifierState), nameof(ExtraBindingModifierState.ClearWorking));

        private static readonly MethodInfo CommitMethod =
            AccessTools.Method(typeof(ExtraBindingModifierState), nameof(ExtraBindingModifierState.Commit));

        private static readonly MethodInfo CloseMethod =
            AccessTools.Method(typeof(Window), nameof(Window.Close), new[] { typeof(bool) });

        private static readonly MethodInfo EndEditingMethod =
            AccessTools.Method(typeof(ExtraBindingModifierState), nameof(ExtraBindingModifierState.EndEditing));

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction instruction in instructions)
            {
                yield return instruction;

                if (instruction.Calls(ResetToDefaultsMethod))
                {
                    yield return new CodeInstruction(OpCodes.Call, ClearWorkingMethod);
                }

                if (instruction.Calls(SaveMethod))
                {
                    yield return new CodeInstruction(OpCodes.Call, CommitMethod);
                }
                if (instruction.Calls(CloseMethod))
                {
                    yield return new CodeInstruction(OpCodes.Call, EndEditingMethod);
                }
            }
        }
    }

    [HarmonyPatch(typeof(Dialog_KeyBindings), MethodType.Constructor)]
    public static class Patch_Dialog_KeyBindings_Constructor
    {
        public static void Postfix(KeyPrefsData ___keyPrefsData)
        {
            ExtraBindingModifierState.BeginEditing();
            ExtraBindingModifierState.EditingData = ___keyPrefsData;
        }
    }

    [HarmonyPatch(typeof(MainTabsRoot), nameof(MainTabsRoot.HandleLowPriorityShortcuts))]
    public static class Patch_MainTabsRoot_HandleLowPriorityShortcuts
    {
        private static readonly MethodInfo EventButtonGetter =
            AccessTools.PropertyGetter(typeof(Event), nameof(Event.button));

        private static readonly MethodInfo ShouldIgnoreTabCloseMethod =
            AccessTools.Method(typeof(ExtraMouseKeybindsMod), nameof(ExtraMouseKeybindsMod.ShouldIgnoreTabClose));

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            int branch = -1;

            for (int i = 0; i < codes.Count - 2; i++)
            {
                bool isTabCloseButtonCheck =
                    codes[i].Calls(EventButtonGetter) &&
                    codes[i + 1].opcode == OpCodes.Ldc_I4_2 &&
                    (codes[i + 2].opcode == OpCodes.Beq || codes[i + 2].opcode == OpCodes.Beq_S);

                if (!isTabCloseButtonCheck)
                {
                    continue;
                }

                if (branch != -1)
                {
                    Log.Warning("[Extra Mouse Keybinds] Multiple tab-close checks. Leaving them unchanged.");
                    return codes;
                }
                branch = i + 2;
            }

            if (branch < 0)
            {
                Log.Warning("[Extra Mouse Keybinds] Tab-close check not found. Leaving shortcuts unchanged.");
                return codes;
            }

            // Only test extra exemptions after vanilla has handled the middle button.
            codes.InsertRange(branch + 1, new[]
            {
                new CodeInstruction(OpCodes.Call, AccessTools.PropertyGetter(typeof(Event), nameof(Event.current))),
                new CodeInstruction(OpCodes.Callvirt, EventButtonGetter),
                new CodeInstruction(OpCodes.Call, ShouldIgnoreTabCloseMethod),
                new CodeInstruction(OpCodes.Brtrue, codes[branch].operand)
            });
            return codes;
        }
    }

    internal static class ExtraCameraKeyboardInput
    {
#if RIMWORLD_1_7
        // Waylith's public GetKey filters focused text fields; dolly only observes the held key.
        private static readonly Func<KeyCode, bool> ReadHeldKey =
            AccessTools.MethodDelegate<Func<KeyCode, bool>>(
                AccessTools.Method(typeof(Input), "GetKeyRaw", new[] { typeof(KeyCode) }));
#endif
        private static int sampledFrame = -1;
        private static KeyCode sampledKeyA;
        private static KeyCode sampledKeyB;
        private static ExtraModifier sampledModifierA;
        private static ExtraModifier sampledModifierB;
        private static bool sampledHeld;

        internal static bool IsHeld(KeyCode keyA, KeyCode keyB,
            ExtraModifier modifierA = ExtraModifier.Default, ExtraModifier modifierB = ExtraModifier.Default)
        {
            if (keyA == KeyCode.None && keyB == KeyCode.None)
            {
                return false;
            }

            int frame = Time.frameCount;

            if (sampledFrame == frame && sampledKeyA == keyA && sampledKeyB == keyB &&
                sampledModifierA == modifierA && sampledModifierB == modifierB)
            {
                return sampledHeld;
            }

            sampledFrame = frame;
            sampledKeyA = keyA;
            sampledKeyB = keyB;
            sampledModifierA = modifierA;
            sampledModifierB = modifierB;
            sampledHeld = false;
            // Only query global keyboard state for configured camera keys, once per frame.
            if (!Input.anyKey && !Input.anyKeyDown)
            {
                return false;
            }

            bool heldA = keyA != KeyCode.None && KeyHeld(keyA);
            // Default preserves the old single-key behavior, including standalone Shift/Ctrl/Alt.
            if (heldA && modifierA == ExtraModifier.Default)
            {
                return sampledHeld = true;
            }

            // Share the physical sample, but still evaluate B when it has a different modifier.
            bool heldB = keyB != KeyCode.None && (keyB == keyA ? heldA : KeyHeld(keyB));
            if (heldB && modifierB == ExtraModifier.Default)
            {
                return sampledHeld = true;
            }

            if (heldA || heldB)
            {
                ExtraModifier heldModifiers = ExtraInput.HeldModifiers();
                sampledHeld =
                    (heldA && ExtraInput.Matches(keyA, modifierA, heldModifiers)) ||
                    (heldB && ExtraInput.Matches(keyB, modifierB, heldModifiers));
            }

            return sampledHeld;
        }

        private static bool KeyHeld(KeyCode key)
        {
#if RIMWORLD_1_7
            return ReadHeldKey(key);
#else
            return Input.GetKey(key);
#endif
        }

    }

    internal sealed class Dialog_CameraDollyKey : Window
    {
        private readonly Action<KeyCode, ExtraModifier> onKeyChosen;
        private ExtraModifier selectedModifier;
        private bool finished;

        public override Vector2 InitialSize => new Vector2(
            Mathf.Min(420f, UI.screenWidth),
            Mathf.Min(200f, UI.screenHeight));

        internal Dialog_CameraDollyKey(Action<KeyCode, ExtraModifier> onKeyChosen, ExtraModifier modifier)
        {
            this.onKeyChosen = onKeyChosen ?? throw new ArgumentNullException(nameof(onKeyChosen));
            selectedModifier = modifier;
            doCloseX = true;
            forcePause = true;
            absorbInputAroundWindow = true;
            closeOnAccept = false;
            closeOnCancel = false;
        }

        public override void DoWindowContents(Rect inRect)
        {
            Event ev = Event.current;

            if (!finished && ev != null && ev.type == EventType.KeyDown)
            {
                KeyCode key = ev.keyCode;

                if (key == KeyCode.Escape)
                {
                    finished = true;
                    ev.Use();
                    Close();
                    return;
                }

                // Mouse and joystick codes follow keyboard codes in Unity's KeyCode enum.
                if (key > KeyCode.None && key < KeyCode.Mouse0)
                {
                    finished = true;
                    ev.Use();
                    onKeyChosen(key, selectedModifier);
                    Close();
                    return;
                }
            }

            GameFont previousFont = Text.Font;
            TextAnchor previousAnchor = Text.Anchor;
            bool previousWordWrap = Text.WordWrap;

            try
            {
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleCenter;
                Text.WordWrap = true;
                Rect modifierRect = Patch_DialogDefineBinding_DoWindowContents.GetModifierRect(inRect);
                Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width,
                    Mathf.Max(0f, modifierRect.y - inRect.y - 6f)), "PressAnyKeyOrEsc".Translate());
                Patch_DialogDefineBinding_DoWindowContents.DrawModifierSelector(inRect, ref selectedModifier);
            }
            finally
            {
                Text.Font = previousFont;
                Text.Anchor = previousAnchor;
                Text.WordWrap = previousWordWrap;
            }
        }
    }

    internal static class ExtraMouseSettingsLayout
    {
        internal const float BindingWidth = 140f;
        internal const float BindingHeight = 28f;
        internal const float BindingGap = 4f;
        internal const float BindingRowHeight = 34f;
        internal const float ResetHeight = 28f;
        internal const float ScrollbarWidth = 20f;
        internal const float HeaderHeight = 40f;
        internal const float FooterHeight = 40f;

        private const float WindowMargins = 36f;
        private const float ScreenEdgeGap = 20f;
        private const float TitleRightPadding = 12f;
        private const float WidthRoundingPadding = 4f;
        internal const float CheckboxLabelOffset = 30f;
        private const float CheckboxHeight = 24f;
        private const float LabelSpacing = 2f;
        internal const float ResetSpacing = 2f;
        private const float DividerHeight = 9f;

        internal static string ButtonLabel(int button) => CheckboxLabelKeys[button].Translate();

        internal static float CheckboxRowHeight(string label, float width) =>
            Mathf.Max(CheckboxHeight, Text.CalcHeight(label, Mathf.Max(1f, width - CheckboxLabelOffset)));

        private static readonly string[] SectionLabelKeys =
        {
            "KRWF_EMK_CameraDollyButtons",
            "KRWF_EMK_CameraDollyKeys",
            "KRWF_EMK_DisableTabClosing",
            "KRWF_EMK_HoldInputMode"
        };

        private static readonly string[] CheckboxLabelKeys =
        {
            "KRWF_EMK_m0Click",
            "KRWF_EMK_m1Click",
            "KRWF_EMK_m2Click",
            "KRWF_EMK_m3Click",
            "KRWF_EMK_m4Click",
            "KRWF_EMK_m5Click",
            "KRWF_EMK_m6Click"
        };

        private static readonly AccessTools.FieldRef<Dialog_ModSettings, Mod> ModRef =
            AccessTools.FieldRefAccess<Dialog_ModSettings, Mod>("mod");

        internal static ExtraMouseKeybindsMod GetMod(Dialog_ModSettings window)
        {
            return ModRef(window) as ExtraMouseKeybindsMod;
        }

        internal static float GetBindingWidth()
        {
            ExtraMouseKeybindsSettings settings = ExtraMouseKeybindsMod.Settings;
            if (settings == null)
            {
                return BindingWidth;
            }

            string labelA = Patch_Dialog_KeyBindings_DrawKeyEntry_Label.FormatWithModifier(
                settings.dollyKeyA.ToStringReadable(), settings.dollyModifierA);
            string labelB = Patch_Dialog_KeyBindings_DrawKeyEntry_Label.FormatWithModifier(
                settings.dollyKeyB.ToStringReadable(), settings.dollyModifierB);
            GameFont previousFont = Text.Font;
            try
            {
                Text.Font = GameFont.Small;
                return Mathf.Max(BindingWidth, Mathf.Ceil(Mathf.Max(
                    Text.CalcSize(labelA).x, Text.CalcSize(labelB).x)) + 20f);
            }
            finally
            {
                Text.Font = previousFont;
            }
        }

        internal static void ResizeOpenWindow(ExtraMouseKeybindsMod mod)
        {
            Dialog_ModSettings window = Find.WindowStack.WindowOfType<Dialog_ModSettings>();
            if (window == null || GetMod(window) != mod)
            {
                return;
            }

            Vector2 size = GetPreferredWindowSize();
            Rect rect = window.windowRect;
            rect.x = Mathf.Clamp(rect.center.x - size.x / 2f, 0f, Mathf.Max(0f, UI.screenWidth - size.x));
            rect.y = Mathf.Clamp(rect.center.y - size.y / 2f, 0f, Mathf.Max(0f, UI.screenHeight - size.y));
            rect.size = size;
            window.windowRect = rect;
        }

        internal static float GetResetWidth()
        {
            GameFont previousFont = Text.Font;
            try
            {
                Text.Font = GameFont.Small;
                return Mathf.Max(70f, Mathf.Ceil(Text.CalcSize("Reset".Translate()).x) + 20f);
            }
            finally
            {
                Text.Font = previousFont;
            }
        }

        internal static float GetContentHeight(float width)
        {
            GameFont previousFont = Text.Font;
            bool previousWordWrap = Text.WordWrap;
            try
            {
                Text.Font = GameFont.Small;
                Text.WordWrap = true;
                float labelWidth = Mathf.Max(1f, width);
                float height = BindingRowHeight + SectionLabelKeys.Length * (ResetSpacing + ResetHeight)
                    + (SectionLabelKeys.Length - 1) * DividerHeight;

                foreach (string key in SectionLabelKeys)
                {
                    height += Text.CalcHeight(key.Translate(), labelWidth) + LabelSpacing;
                }

                for (int i = 0; i < CheckboxLabelKeys.Length; i++)
                {
                    float rowHeight = CheckboxRowHeight(ButtonLabel(i), width);
                    // Mouse 0-2 occur once; Mouse 3-6 occur in all three mouse sections.
                    height += rowHeight * (i < 3 ? 1 : 3);
                }

                return Mathf.Ceil(height);
            }
            finally
            {
                Text.WordWrap = previousWordWrap;
                Text.Font = previousFont;
            }
        }

        internal static Vector2 GetPreferredWindowSize()
        {
            GameFont previousFont = Text.Font;
            try
            {
                Text.Font = GameFont.Small;
                float contentWidth = Mathf.Max(GetBindingWidth() * 2f + BindingGap, GetResetWidth());
                foreach (string key in SectionLabelKeys)
                {
                    contentWidth = Mathf.Max(contentWidth, Text.CalcSize(key.Translate()).x);
                }

                foreach (string key in CheckboxLabelKeys)
                {
                    contentWidth = Mathf.Max(contentWidth,
                        Text.CalcSize(key.Translate()).x + CheckboxLabelOffset);
                }

                Text.Font = GameFont.Medium;
                contentWidth = Mathf.Max(contentWidth,
                    Text.CalcSize("KRWF_EMK_SettingsCategory".Translate()).x + TitleRightPadding);

                // UI dimensions already account for the user's UI scale.
                float maxWidth = Mathf.Max(1f, UI.screenWidth - ScreenEdgeGap);
                float maxHeight = Mathf.Max(1f, UI.screenHeight - ScreenEdgeGap);
                float width = Mathf.Min(maxWidth,
                    Mathf.Ceil(contentWidth + WidthRoundingPadding) + WindowMargins);
                float height = GetContentHeight(width - WindowMargins)
                    + WindowMargins + HeaderHeight + FooterHeight;

                if (height > maxHeight)
                {
                    // Reserve the scrollbar without narrowing the measured content when space permits.
                    width = Mathf.Min(maxWidth, width + ScrollbarWidth);
                    height = GetContentHeight(width - WindowMargins - ScrollbarWidth)
                        + WindowMargins + HeaderHeight + FooterHeight;
                }

                return new Vector2(width, Mathf.Min(height, maxHeight));
            }
            finally
            {
                Text.Font = previousFont;
            }
        }

        internal static void DrawWindowContents(ExtraMouseKeybindsMod mod, Rect inRect)
        {
            GameFont previousFont = Text.Font;
            TextAnchor previousAnchor = Text.Anchor;
            bool previousWordWrap = Text.WordWrap;
            try
            {
                Text.Anchor = TextAnchor.UpperLeft;
                Text.WordWrap = true;
                Text.Font = GameFont.Medium;
                Widgets.Label(new Rect(0f, 0f, Mathf.Max(1f, inRect.width - TitleRightPadding), 35f),
                    mod.SettingsCategory());

                Text.Font = GameFont.Small;
                mod.DoSettingsWindowContents(new Rect(0f, HeaderHeight, inRect.width,
                    Mathf.Max(0f, inRect.height - HeaderHeight - FooterHeight)));
            }
            finally
            {
                Text.WordWrap = previousWordWrap;
                Text.Anchor = previousAnchor;
                Text.Font = previousFont;
            }
        }
    }

    [HarmonyPatch(typeof(Dialog_ModSettings), "get_InitialSize")]
    internal static class Patch_ExtraMouseSettings_InitialSize
    {
        private static void Postfix(Dialog_ModSettings __instance, ref Vector2 __result)
        {
            if (ExtraMouseSettingsLayout.GetMod(__instance) != null)
            {
                __result = ExtraMouseSettingsLayout.GetPreferredWindowSize();
            }
        }
    }

    [HarmonyPatch(typeof(Dialog_ModSettings), nameof(Dialog_ModSettings.DoWindowContents))]
    internal static class Patch_ExtraMouseSettings_DoWindowContents
    {
        private static bool Prefix(Dialog_ModSettings __instance, Rect inRect)
        {
            ExtraMouseKeybindsMod mod = ExtraMouseSettingsLayout.GetMod(__instance);
            if (mod == null)
            {
                return true;
            }

            ExtraMouseSettingsLayout.DrawWindowContents(mod, inRect);
            return false;
        }
    }
}
