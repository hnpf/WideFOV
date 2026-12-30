using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR;
using UnityEngine.XR.Management;

namespace WideFOV
{
    [BepInPlugin(PluginId, "WideFOV", "0.1.0")]
    public sealed class Plugin : BaseUnityPlugin
    {
        internal const string PluginId = "com.virex.gorillatag.widefov";

        // note to self lower = wider and 1 = vanilla
        private const float MinK = 0.7f;
        private const float MaxK = 1.0f;

        private enum LobbyKind { Disconnected, Modded, Private, Public, Unknown }

        internal static ManualLogSource Log { get; private set; }

        public static float CurrentKx { get; private set; } = 1f;
        public static float CurrentKy { get; private set; } = 1f;
        public static float EffectiveTargetKx => IsFovActive ? (_cfgSeparateHV.Value ? _cfgKx.Value : _cfgK.Value) : 1f;
        public static float EffectiveTargetKy => IsFovActive ? (_cfgSeparateHV.Value ? _cfgKy.Value : _cfgK.Value) : 1f;

        public static bool IsFovActive
        {
            get
            {
                if (!_wideEnabled) return false;
                if (!ModdedOnly.Value) return true;

                LobbyKind kind = EffectiveLobbyKind;
                if (kind == LobbyKind.Modded) return true;
                return AllowPrivate.Value && (kind == LobbyKind.Private || kind == LobbyKind.Disconnected);
            }
        }

        // in a room but not classified yet gets treated as unknown so it stays off
        private static LobbyKind EffectiveLobbyKind
        {
            get
            {
                if (_lobbyKind == LobbyKind.Disconnected && NetworkSystem.Instance != null && NetworkSystem.Instance.InRoom)
                    return LobbyKind.Unknown;
                return _lobbyKind;
            }
        }

        public static ConfigEntry<bool> ModdedOnly { get; private set; }
        public static ConfigEntry<bool> AllowPrivate { get; private set; }

        private static ConfigEntry<float> _cfgK, _cfgKx, _cfgKy;
        private static ConfigEntry<bool> _cfgSeparateHV;
        private static ConfigEntry<float> _cfgSmoothTime, _cfgJoinFadeTime, _cfgHoldSec, _cfgRenderScale;
        private static ConfigEntry<bool> _cfgForceFirstPerson;
        private static ConfigEntry<string> _cfgLeftBtn, _cfgRightBtn;
        private static ConfigEntry<Key> _cfgToggleKey;

        private static InputFeatureUsage<bool>? _leftUsage, _rightUsage;
        private static string _leftName, _rightName;

        private static bool _wideEnabled = true;

        private static float _easeFromX = 1f, _easeToX = 1f;
        private static float _easeFromY = 1f, _easeToY = 1f;
        private static float _easeT = 1f;
        private static float _easeDur = 0.5f;
        private static bool _useJoinFade;

        private static LobbyKind _lobbyKind = LobbyKind.Disconnected;
        private static string _lobbyStatus = "Disconnected";
        private static string _xrLoaderName = "Pending...";
        private static bool _loggedXrLoader;
        private static float _lastRenderScale = -1f;

        private bool _showGui = true;
        private bool _lastShowGui = true;
        private bool _showSettings;
        private Rect _winRect = new Rect(20, 20, 320, 220);
        private CursorLockMode _prevLockMode = CursorLockMode.None;
        private bool _prevCursorVisible = true;

        private float _holdTimer;
        private bool _holdLatched;
        private float _cachedHz = 90f;
        private float _nextHzCheck;
        private bool _wasInRoom;

        private bool _firstPersonApplied;
        private bool _prevThirdPersonActive = true;
        private GameViewRenderMode _prevMirrorMode = GameViewRenderMode.None;

        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;
            BindConfig();
            RefreshInputUsages();
            Config.SettingChanged += OnSettingChanged;

            SnapTo(EffectiveTargetKx, EffectiveTargetKy);

            if (!ModdedOnly.Value)
                WarnPublicLobbies();

            _harmony = new Harmony(PluginId);
            FovPatches.Apply(_harmony);

            LogActiveXrLoader();
        }

        private void BindConfig()
        {
            _cfgK = BindFloat("General", "FovScale", 0.9f, MinK, MaxK, "Projection scale k (0.7 = wider, 1.0 = vanilla)");
            _cfgSmoothTime = BindFloat("General", "SmoothingTime", 0.5f, 0f, 2f, "Smoothing time in seconds");
            _cfgJoinFadeTime = BindFloat("General", "RoomJoinFadeTime", 3f, 0f, 10f, "Fade-in time on room join in seconds");
            _cfgRenderScale = BindFloat("General", "RenderScale", 1f, 0.8f, 1.5f, "XR eye texture resolution scale");
            _cfgForceFirstPerson = Config.Bind("General", "ForceDesktopFirstPerson", false, "Disable third-person desktop camera and mirror VR view");

            _cfgSeparateHV = Config.Bind("Advanced", "SeparateHV", false, "Use separate horizontal and vertical k");
            _cfgKx = BindFloat("Advanced", "FovScaleX", 0.9f, MinK, MaxK, "Horizontal k (0.7 - 1.0)");
            _cfgKy = BindFloat("Advanced", "FovScaleY", 0.9f, MinK, MaxK, "Vertical k (0.7 - 1.0)");

            ModdedOnly = Config.Bind("Lobbies", "ModdedOnly", true, "Only allow wide FOV in allowed lobbies (fails closed on public/unknown)");
            AllowPrivate = Config.Bind("Lobbies", "AllowPrivate", true, "Allow wide FOV in private/offline rooms");

            _cfgLeftBtn = Config.Bind("Toggle", "LeftControllerButton", "secondaryButton", "Left XR InputFeatureUsage<bool> name (secondaryButton = Y)");
            _cfgRightBtn = Config.Bind("Toggle", "RightControllerButton", "secondaryButton", "Right XR InputFeatureUsage<bool> name (secondaryButton = B)");
            _cfgHoldSec = BindFloat("Toggle", "HoldSeconds", 0.5f, 0.1f, 3f, "Seconds to hold controller button to toggle");
            _cfgToggleKey = Config.Bind("Toggle", "BackupKey", Key.F6, "Keyboard key to toggle wide/vanilla");
        }

        // AcceptableValueRange clamp upon load and on set, no manual clamping needed
        private ConfigEntry<float> BindFloat(string section, string key, float def, float min, float max, string desc)
        {
            return Config.Bind(section, key, def, new ConfigDescription(desc, new AcceptableValueRange<float>(min, max)));
        }

        private void OnEnable()
        {
            _lastRenderScale = -1f;
        }

        private void OnDisable()
        {
            RestoreEverything();
        }

        private void OnDestroy()
        {
            Config.SettingChanged -= OnSettingChanged;
            RestoreEverything();
            FovPatches.Unpatch(_harmony);
            _harmony = null;
        }

        private void RestoreEverything()
        {
            RestoreCursor();
            RestoreDesktopView();
            _lastRenderScale = 1f;
            XRSettings.eyeTextureResolutionScale = 1f;
        }

        private static void OnSettingChanged(object sender, SettingChangedEventArgs e)
        {
            if (e?.ChangedSetting == _cfgLeftBtn || e?.ChangedSetting == _cfgRightBtn)
                RefreshInputUsages();
        }

        private static void WarnPublicLobbies()
        {
            Log.LogWarning("ModdedOnly is now off, using mods in public lobbies can get you banned!");
        }

        private static void RefreshInputUsages()
        {
            _leftName = _cfgLeftBtn.Value?.Trim() ?? "";
            _leftUsage = _leftName.Length == 0 ? null : new InputFeatureUsage<bool>(_leftName);

            _rightName = _cfgRightBtn.Value?.Trim() ?? "";
            _rightUsage = _rightName.Length == 0 ? null : new InputFeatureUsage<bool>(_rightName);
        }

        private void Update()
        {
            LogFrameSpikes();

            if (!_loggedXrLoader)
                LogActiveXrLoader();

            SyncLobbyState();
            HandleKeyboard();
            UpdateControllerHold();
            UpdateEase();
            SyncRenderScale();
            SyncDesktopFirstPerson();
            SyncCursorState();
        }

        private void LogFrameSpikes()
        {
            float dt = Time.unscaledDeltaTime;
            float budget = 1f / GetHeadsetRefreshRate();
            if (dt > 1.5f * budget)
                Log.LogWarning($"Frame spike at t={Time.unscaledTime:F2}s: {dt * 1000f:F1}ms (budget {budget * 1000f:F1}ms @ {_cachedHz:F0}Hz, kx={CurrentKx:F3})");
        }

        private void HandleKeyboard()
        {
            Keyboard kb = Keyboard.current;
            if (kb == null) return;

            if (kb[Key.F7].wasPressedThisFrame)
                _showGui = !_showGui;

            if (_cfgToggleKey.Value != Key.None && kb[_cfgToggleKey.Value].wasPressedThisFrame)
                FlipWide("Keyboard");
        }

        private static void UpdateEase()
        {
            // turning off is instant on purpose. only turning on / changing k eases
            if (!IsFovActive)
            {
                if (!Mathf.Approximately(CurrentKx, 1f) || !Mathf.Approximately(CurrentKy, 1f))
                {
                    SnapTo(1f, 1f);
                    FovPatches.ResetLogState();
                }
                return;
            }

            float tx = EffectiveTargetKx;
            float ty = EffectiveTargetKy;

            if (!Mathf.Approximately(_easeToX, tx) || !Mathf.Approximately(_easeToY, ty))
            {
                _easeFromX = CurrentKx;
                _easeFromY = CurrentKy;
                _easeToX = tx;
                _easeToY = ty;
                _easeDur = _useJoinFade ? _cfgJoinFadeTime.Value : _cfgSmoothTime.Value;
                _useJoinFade = false;
                _easeT = _easeDur <= 0.001f ? 1f : 0f;
                FovPatches.ResetLogState();
                Log.LogInfo($"Target k changed -> kx={tx:F3}, ky={ty:F3} (dur={_easeDur:F2}s)");
            }

            if (_easeT < 1f)
            {
                // capped to prevent lag spikes skipping the whole fade
                float dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
                _easeT = Mathf.Min(1f, _easeT + dt / _easeDur);
                CurrentKx = Mathf.SmoothStep(_easeFromX, _easeToX, _easeT);
                CurrentKy = Mathf.SmoothStep(_easeFromY, _easeToY, _easeT);
            }
            else
            {
                CurrentKx = _easeToX;
                CurrentKy = _easeToY;
            }
        }

        private static void SnapTo(float kx, float ky)
        {
            CurrentKx = _easeFromX = _easeToX = kx;
            CurrentKy = _easeFromY = _easeToY = ky;
            _easeT = 1f;
        }

        private static void SyncRenderScale()
        {
            float target = IsFovActive ? _cfgRenderScale.Value : 1f;
            if (Mathf.Approximately(_lastRenderScale, target) &&
                Mathf.Approximately(XRSettings.eyeTextureResolutionScale, target))
                return;

            _lastRenderScale = target;
            XRSettings.eyeTextureResolutionScale = target;
        }

        private void SyncLobbyState()
        {
            NetworkSystem net = NetworkSystem.Instance;
            bool inRoom = net != null && net.InRoom;
            if (inRoom == _wasInRoom) return;
            _wasInRoom = inRoom;

            if (inRoom) OnRoomJoined(net);
            else OnRoomLeft();
        }

        private void OnRoomJoined(NetworkSystem net)
        {
            string mode = net.GameModeString;
            bool hasMode = !string.IsNullOrEmpty(mode);

            if (hasMode && mode.IndexOf("MODDED", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _lobbyKind = LobbyKind.Modded;
                _lobbyStatus = $"Modded ({mode})";
            }
            else if (net.SessionIsPrivate)
            {
                _lobbyKind = LobbyKind.Private;
                _lobbyStatus = "Private";
            }
            else if (hasMode)
            {
                _lobbyKind = LobbyKind.Public;
                _lobbyStatus = $"Public ({mode})";
            }
            else
            {
                _lobbyKind = LobbyKind.Unknown;
                _lobbyStatus = "Unknown";
            }

            _useJoinFade = IsFovActive;
            if (!IsFovActive)
                SnapTo(1f, 1f);

            FovPatches.ResetLogState();
            Log.LogInfo($"RoomJoined: {_lobbyStatus}, active={IsFovActive}");
        }

        private void OnRoomLeft()
        {
            _lobbyKind = LobbyKind.Disconnected;
            _lobbyStatus = "Disconnected";
            _holdTimer = 0f;
            _holdLatched = false;
            _useJoinFade = false;
            SnapTo(1f, 1f);
            FovPatches.ResetLogState();
            Log.LogInfo($"RoomLeft: reset state, lobby={_lobbyStatus}, active={IsFovActive}");
        }

        private void UpdateControllerHold()
        {
            bool pressed = IsPressed(XRNode.LeftHand, _leftName, _leftUsage) ||
                           IsPressed(XRNode.RightHand, _rightName, _rightUsage);

            if (!pressed)
            {
                _holdTimer = 0f;
                _holdLatched = false;
                return;
            }

            // let go to re-arm
            if (_holdLatched) return;

            _holdTimer += Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            if (_holdTimer < _cfgHoldSec.Value) return;

            _holdLatched = true;
            FlipWide("Controller");
        }

        private static bool IsPressed(XRNode node, string name, InputFeatureUsage<bool>? usage)
        {
            // raw XR input as fallback, with the games own poller used first 
            ControllerInputPoller poller = ControllerInputPoller.instance;
            if (poller != null)
            {
                bool left = node == XRNode.LeftHand;
                switch (name)
                {
                    case "secondaryButton": return left ? poller.leftControllerSecondaryButton : poller.rightControllerSecondaryButton;
                    case "primaryButton": return left ? poller.leftControllerPrimaryButton : poller.rightControllerPrimaryButton;
                    case "triggerButton": return left ? poller.leftControllerTriggerButton : poller.rightControllerTriggerButton;
                    case "gripButton": return left ? poller.leftGrab : poller.rightGrab;
                }
            }

            if (!usage.HasValue) return false;
            UnityEngine.XR.InputDevice dev = InputDevices.GetDeviceAtXRNode(node);
            return dev.isValid && dev.TryGetFeatureValue(usage.Value, out bool val) && val;
        }

        private static void FlipWide(string source)
        {
            _wideEnabled = !_wideEnabled;
            _useJoinFade = false;
            if (!_wideEnabled)
                SnapTo(1f, 1f);
            Log.LogInfo($"WideFOV toggled {(_wideEnabled ? "ON" : "OFF")} via {source}");
        }

        private void SyncDesktopFirstPerson()
        {
            if (!_cfgForceFirstPerson.Value)
            {
                RestoreDesktopView();
                return;
            }

            GameObject cam = GorillaTagger.Instance != null ? GorillaTagger.Instance.thirdPersonCamera : null;
            if (!_firstPersonApplied)
            {
                _firstPersonApplied = true;
                _prevMirrorMode = XRSettings.gameViewRenderMode;
                if (cam != null) _prevThirdPersonActive = cam.activeSelf;
            }

            // re-checked every frame in case the game flips
            if (cam != null && cam.activeSelf)
                cam.SetActive(false);

            if (XRSettings.gameViewRenderMode != GameViewRenderMode.LeftEye)
                XRSettings.gameViewRenderMode = GameViewRenderMode.LeftEye;
        }

        private void RestoreDesktopView()
        {
            if (!_firstPersonApplied) return;
            _firstPersonApplied = false;

            GameObject cam = GorillaTagger.Instance != null ? GorillaTagger.Instance.thirdPersonCamera : null;
            if (cam != null)
                cam.SetActive(_prevThirdPersonActive);

            XRSettings.gameViewRenderMode = _prevMirrorMode;
        }

        private void SyncCursorState()
        {
            if (_showGui == _lastShowGui) return;
            _lastShowGui = _showGui;

            if (_showGui)
            {
                _prevLockMode = Cursor.lockState;
                _prevCursorVisible = Cursor.visible;
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            else
            {
                Cursor.lockState = _prevLockMode;
                Cursor.visible = _prevCursorVisible;
            }
        }

        private void RestoreCursor()
        {
            if (!_lastShowGui) return;
            Cursor.lockState = _prevLockMode;
            Cursor.visible = _prevCursorVisible;
            _lastShowGui = false;
        }

        private float GetHeadsetRefreshRate()
        {
            if (Time.unscaledTime < _nextHzCheck) return _cachedHz;
            _nextHzCheck = Time.unscaledTime + 2f;

            XRDisplaySubsystem display = XRGeneralSettings.Instance?.Manager?.activeLoader?.GetLoadedSubsystem<XRDisplaySubsystem>();
            if (display != null && display.running && display.TryGetDisplayRefreshRate(out float hz) && hz > 1f)
                return _cachedHz = hz;

#pragma warning disable CS0618
            if (XRDevice.refreshRate > 1f)
                _cachedHz = XRDevice.refreshRate;
#pragma warning restore CS0618

            return _cachedHz;
        }

        private static void LogActiveXrLoader()
        {
            XRLoader loader = XRGeneralSettings.Instance?.Manager?.activeLoader;
            if (loader == null) return;

            _xrLoaderName = $"{loader.name} ({loader.GetType().Name})";
            _loggedXrLoader = true;
            Log.LogInfo($"Active XR Loader: {_xrLoaderName}");
        }

        private void OnGUI()
        {
            if (!_showGui) return;
            _winRect = GUILayout.Window(94821, _winRect, DrawWindow, "WideFOV (F7)", GUILayout.Width(320));
        }

        private void DrawWindow(int id)
        {
            GUILayout.BeginVertical();

            GUILayout.Label($"State: {(_wideEnabled ? "ON" : "OFF")} | Applied: {(IsFovActive ? "YES" : "NO")}");
            GUILayout.Label($"Lobby: {EffectiveLobbyKind} ({_lobbyStatus})");
            GUILayout.Label($"XR: {_xrLoaderName} | PatchRan: {FovPatches.PatchRan}");

            if (_cfgSeparateHV.Value)
            {
                Slider($"Horiz k: {_cfgKx.Value:F3} (eased {CurrentKx:F3})", _cfgKx);
                Slider($"Vert k: {_cfgKy.Value:F3} (eased {CurrentKy:F3})", _cfgKy);
            }
            else
            {
                Slider($"Target k: {_cfgK.Value:F3} | Eased: {CurrentKx:F3}", _cfgK);
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Mild 0.9")) ApplyPreset(0.9f);
            if (GUILayout.Button("Wide 0.8")) ApplyPreset(0.8f);
            if (GUILayout.Button("Unhinged 0.7")) ApplyPreset(0.7f);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(_wideEnabled ? "Turn OFF" : "Turn ON"))
                FlipWide("GUI");
            if (GUILayout.Button(_showSettings ? "Hide Settings" : "Settings"))
                _showSettings = !_showSettings;
            GUILayout.EndHorizontal();

            _cfgForceFirstPerson.Value = GUILayout.Toggle(_cfgForceFirstPerson.Value, "Force Desktop First Person (VR)");

            if (_showSettings)
                DrawSettings();

            GUILayout.EndVertical();
            GUI.DragWindow(new Rect(0, 0, 10000, 20));
        }

        // slider bounds come straight from the config entrys range
        private static void Slider(string label, ConfigEntry<float> entry)
        {
            var range = (AcceptableValueRange<float>)entry.Description.AcceptableValues;
            GUILayout.Label(label);
            entry.Value = GUILayout.HorizontalSlider(entry.Value, range.MinValue, range.MaxValue);
        }

        private static void ApplyPreset(float k)
        {
            _cfgK.Value = _cfgKx.Value = _cfgKy.Value = k;
        }

        private void DrawSettings()
        {
            GUILayout.Space(6);

            Slider($"Smoothing: {_cfgSmoothTime.Value:F2}s", _cfgSmoothTime);
            Slider($"Room Join Fade: {_cfgJoinFadeTime.Value:F1}s", _cfgJoinFadeTime);
            Slider($"Toggle Hold: {_cfgHoldSec.Value:F2}s", _cfgHoldSec);
            Slider($"Render Scale: {_cfgRenderScale.Value:F2}x", _cfgRenderScale);

            _cfgSeparateHV.Value = GUILayout.Toggle(_cfgSeparateHV.Value, "Advanced: Separate H/V k");

            bool modOnly = GUILayout.Toggle(ModdedOnly.Value, "Modded Only");
            if (modOnly != ModdedOnly.Value)
            {
                ModdedOnly.Value = modOnly;
                if (!modOnly) WarnPublicLobbies();
                FovPatches.ResetLogState();
            }

            bool allowPriv = GUILayout.Toggle(AllowPrivate.Value, "Allow Private / Offline");
            if (allowPriv != AllowPrivate.Value)
            {
                AllowPrivate.Value = allowPriv;
                FovPatches.ResetLogState();
            }

            if (GUILayout.Button("Reset to Defaults"))
                ResetToDefaults();
        }

        private static void ResetToDefaults()
        {
            ConfigEntryBase[] entries =
            {
                _cfgK, _cfgKx, _cfgKy, _cfgSeparateHV, _cfgSmoothTime, _cfgJoinFadeTime,
                _cfgHoldSec, _cfgRenderScale, _cfgForceFirstPerson, ModdedOnly, AllowPrivate
            };

            foreach (ConfigEntryBase entry in entries)
                entry.BoxedValue = entry.DefaultValue;

            FovPatches.ResetLogState();
        }
    }
}
