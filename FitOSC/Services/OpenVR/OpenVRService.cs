using System.Numerics;
using System.Runtime.InteropServices;
using FitOSC.Models;
using FitOSC.Services.OpenVR;
using FitOSC.Services.State;

// ReSharper disable once CheckNamespace
namespace Valve.VR;

public class OpenVRService(IServiceProvider services) : IHostedService, IDisposable
{
    public const string AppKey = "fitosc.treadmill";

    public delegate void DataUpdateReceivedEventHandler(OpenVRDataEvent e);
    public delegate void ActionEventReceivedEventHandler(OpenVRActionEvent e);

    private static (float yaw, float pitch, float roll)? _initialDirection;

    private readonly ILogger<OpenVRService>? _logger = services.GetService<ILogger<OpenVRService>>();
    private readonly AppStateService? _appStateService = services.GetService<AppStateService>();
    private CancellationTokenSource? _cancellationTokenSource;
    private EVRInitError _initError;
    private bool _isRunning;
    private bool _isReconnecting = false;
    private int _reconnectionAttempts = 0;
    private bool _actionsInitialized = false;

    // Polling rate constants (in milliseconds)
    private const int ActivePollingRateMs = 20;   // 50Hz when walking mode is active
    private const int IdlePollingRateMs = 100;    // 10Hz when walking mode is disabled

    // SteamVR stores tracker roles under this settings section, keyed by "/devices/<registered device type>"
    private const string WaistTrackerRole = "TrackerRole_Waist";
    private static readonly TimeSpan WaistScanInterval = TimeSpan.FromSeconds(2);
    private uint _waistIndex = OpenVR.k_unTrackedDeviceIndexInvalid;
    private DateTime _nextWaistScan = DateTime.MinValue;

    // SteamVR Action Handles
    private ulong _actionSetHandle;
    private ulong _speedModifierHandle;
    private ulong _speedStepHoldHandle;

    // Speed stick flicks while the speed step button is held: enter past StepEnter, re-arm below StepRelease.
    private const float SpeedStepEnter = 0.7f;
    private const float SpeedStepRelease = 0.3f;
    private int _speedStepDirection;
    private ulong _manualMovementHandle;
    private ulong _toggleWalkingHandle;
    private ulong _recenterYawHandle;
    private ulong _overrideSpeedUpHandle;
    private ulong _overrideSpeedDownHandle;
    private ulong _tempSpeedUpHandle;
    private ulong _tempSpeedDownHandle;
    private ulong _treadmillEnableHandle;
    private ulong _treadmillPauseHandle;
    private ulong _treadmillSpeedUpHandle;
    private ulong _treadmillSlowDownHandle;
    private ulong _treadmillInclineUpHandle;
    private ulong _treadmillInclineDownHandle;
    private ulong _enableDynamicHandle;
    private ulong _walkingSpeedUpHandle;
    private ulong _walkingSpeedDownHandle;
    private ulong _enableOverrideHandle;
    private ulong _swapWalkingModeHandle;
    private ulong _preset1Handle;
    private ulong _preset2Handle;
    private ulong _preset3Handle;
    private ulong _preset4Handle;

    public bool IsMonitoring { get; private set; }
    public bool ActionsAvailable => _actionsInitialized;
    public bool HasWaistTracker => _waistIndex != OpenVR.k_unTrackedDeviceIndexInvalid;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Check if VR is disabled via launch argument
        if (FitOSC.App.DisableVR)
        {
            _logger?.LogInformation("OpenVR service disabled via --no-vr flag");
            _appStateService?.PublishInterfaceConnectionStatuses(AppInterface.VR, ConnectionStatus.Disconnected);
            return;
        }

        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        _logger?.LogInformation("OpenVR service starting...");
        _isRunning = true;

        // Auto-start VR monitoring
        StartMonitoring();

        try
        {
            Task.Run(() => PollVrEvents(_cancellationTokenSource.Token), _cancellationTokenSource.Token);
        }
        catch (OperationCanceledException)
        {
            _logger?.LogWarning("VR event polling was canceled.");
        }
        catch (Exception ex)
        {
            _logger?.LogError($"An error occurred in VR event polling: {ex.Message}");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _isRunning = false;

        // Signal the cancellation of the VR event polling task
        _cancellationTokenSource?.Cancel();
        _cancellationTokenSource = null;
        OpenVR.Shutdown();
        // Shutdown OpenVR when the service stops
        return Task.CompletedTask;
    }


    ~OpenVRService()
    {
        Dispose(false);
    }

    public event DataUpdateReceivedEventHandler? OnDataUpdateReceived;
    public event ActionEventReceivedEventHandler? OnActionReceived;

    private bool InitializeActions()
    {
        try
        {
            var manifestFolder = SteamVRManifestFolder.Prepare();
            var actionManifestPath = Path.Combine(manifestFolder, "actions.json");
            var appManifestPath = Path.Combine(manifestFolder, SteamVRManifestFolder.AppManifest);

            if (!File.Exists(actionManifestPath))
            {
                _logger?.LogWarning("SteamVR action manifest not found at: {Path}", actionManifestPath);
                return false;
            }

            // Register the application manifest so FitOSC appears in SteamVR bindings UI
            if (File.Exists(appManifestPath))
            {
                var appError = OpenVR.Applications.AddApplicationManifest(appManifestPath, false);
                if (appError != EVRApplicationError.None)
                {
                    _logger?.LogWarning("Failed to register app manifest (non-critical): {Error}", appError);
                }
                else if (!OpenVR.Applications.IsApplicationInstalled(AppKey))
                {
                    // SteamVR reports no error when it skips an app in the manifest.
                    _logger?.LogWarning("SteamVR skipped the FitOSC app manifest; vrserver.txt has the reason");
                }
                else
                {
                    _logger?.LogInformation("FitOSC registered with SteamVR");
                }
            }

            // Set the action manifest path
            var error = OpenVR.Input.SetActionManifestPath(actionManifestPath);
            if (error != EVRInputError.None)
            {
                _logger?.LogError("Failed to set action manifest path: {Error}", error);
                return false;
            }

            // Get action set handle
            error = OpenVR.Input.GetActionSetHandle("/actions/fitosc", ref _actionSetHandle);
            if (error != EVRInputError.None)
            {
                _logger?.LogError("Failed to get action set handle: {Error}", error);
                return false;
            }

            // Get action handles
            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/SpeedModifier", ref _speedModifierHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get SpeedModifier action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/ManualMovement", ref _manualMovementHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get ManualMovement action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/ToggleWalking", ref _toggleWalkingHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get ToggleWalking action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/RecenterYaw", ref _recenterYawHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get RecenterYaw action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/OverrideSpeedUp", ref _overrideSpeedUpHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get OverrideSpeedUp action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/OverrideSpeedDown", ref _overrideSpeedDownHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get OverrideSpeedDown action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/TempSpeedUp", ref _tempSpeedUpHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get TempSpeedUp action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/SpeedStepHold", ref _speedStepHoldHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get SpeedStepHold action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/TempSpeedDown", ref _tempSpeedDownHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get TempSpeedDown action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/TreadmillEnable", ref _treadmillEnableHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get TreadmillEnable action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/TreadmillPause", ref _treadmillPauseHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get TreadmillPause action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/TreadmillSpeedUp", ref _treadmillSpeedUpHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get TreadmillSpeedUp action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/TreadmillSlowDown", ref _treadmillSlowDownHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get TreadmillSlowDown action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/TreadmillInclineUp", ref _treadmillInclineUpHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get TreadmillInclineUp action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/TreadmillInclineDown", ref _treadmillInclineDownHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get TreadmillInclineDown action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/EnableDynamic", ref _enableDynamicHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get EnableDynamic action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/WalkingSpeedUp", ref _walkingSpeedUpHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get WalkingSpeedUp action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/WalkingSpeedDown", ref _walkingSpeedDownHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get WalkingSpeedDown action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/EnableOverride", ref _enableOverrideHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get EnableOverride action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/SwapWalkingMode", ref _swapWalkingModeHandle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get SwapWalkingMode action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/Preset1", ref _preset1Handle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get Preset1 action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/Preset2", ref _preset2Handle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get Preset2 action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/Preset3", ref _preset3Handle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get Preset3 action handle: {Error}", error);

            error = OpenVR.Input.GetActionHandle("/actions/fitosc/in/Preset4", ref _preset4Handle);
            if (error != EVRInputError.None)
                _logger?.LogWarning("Failed to get Preset4 action handle: {Error}", error);

            _logger?.LogInformation("SteamVR actions initialized successfully. Handles: ActionSet={ActionSet}, SpeedMod={Speed}, Manual={Manual}, Toggle={Toggle}, Recenter={Recenter}",
                _actionSetHandle, _speedModifierHandle, _manualMovementHandle, _toggleWalkingHandle, _recenterYawHandle);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to initialize SteamVR actions");
            return false;
        }
    }


    private bool TryInitialize()
    {
        OpenVR.Shutdown();
        _actionsInitialized = false;
        _waistIndex = OpenVR.k_unTrackedDeviceIndexInvalid;
        _nextWaistScan = DateTime.MinValue;

        // Background attaches only to a running SteamVR. Overlay would launch SteamVR on every reconnect attempt,
        // which keeps it from being quit and races a user-started SteamVR into a critical error.
        OpenVR.Init(ref _initError, EVRApplicationType.VRApplication_Background);
        if (_initError != EVRInitError.None)
        {
            var errorMessage = _initError switch
            {
                EVRInitError.Init_HmdNotFound => "VR headset not found. Make sure your headset is connected.",
                EVRInitError.Init_VRClientDLLNotFound => "SteamVR is not installed or not found.",
                EVRInitError.Init_InterfaceNotFound => "SteamVR is not running. Please start SteamVR.",
                EVRInitError.Init_PathRegistryNotFound => "SteamVR path registry not found. Try reinstalling SteamVR.",
                EVRInitError.Init_NoConfigPath => "SteamVR configuration path not found.",
                _ => ""
            };
            if (string.IsNullOrEmpty(errorMessage))
                return false;

            _logger?.LogError(errorMessage);
            return false;
        }

        _logger?.LogInformation("OpenVR initialized successfully. VR headset detected.");

        // Initialize SteamVR actions
        _actionsInitialized = InitializeActions();
        if (!_actionsInitialized)
        {
            _logger?.LogWarning("SteamVR actions not available. Controller bindings will not work.");
        }

        // Reset logging flags so warnings surface again after reconnection
        _loggedActionDebug = false;
        _loggedActionSuccess = false;

        return true;
    }

    public void StartMonitoring()
    {
        bool success = TryInitialize();
        IsMonitoring = success;

        // Publish connection status
        if (success)
        {
            _appStateService?.PublishInterfaceConnectionStatuses(AppInterface.VR, ConnectionStatus.Connected);
            _isReconnecting = false; // Stop any reconnection attempts
        }
        else
        {
            _appStateService?.PublishInterfaceConnectionStatuses(AppInterface.VR, ConnectionStatus.Error);
            // Start auto-reconnect loop
            _ = StartReconnectLoop();
        }
    }

    public void StopMonitoring()
    {
        IsMonitoring = false;
        _isReconnecting = false; // Stop reconnection attempts

        // Publish disconnected status
        _appStateService?.PublishInterfaceConnectionStatuses(AppInterface.VR, ConnectionStatus.Disconnected);
    }

    public bool GetAutoLaunch()
    {
        try
        {
            if (OpenVR.Applications == null)
                return false;

            return OpenVR.Applications.GetApplicationAutoLaunch(AppKey);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to get auto-launch status");
            return false;
        }
    }

    public bool SetAutoLaunch(bool enabled)
    {
        try
        {
            if (OpenVR.Applications == null)
            {
                _logger?.LogWarning("Cannot set auto-launch: OpenVR.Applications not available");
                return false;
            }

            var error = OpenVR.Applications.SetApplicationAutoLaunch(AppKey, enabled);
            if (error != EVRApplicationError.None)
            {
                _logger?.LogError("Failed to set auto-launch: {Error}", error);
                return false;
            }

            _logger?.LogInformation("SteamVR auto-launch {Status}", enabled ? "enabled" : "disabled");
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to set auto-launch status");
            return false;
        }
    }

    private async Task StartReconnectLoop()
    {
        if (_isReconnecting) return;
        _isReconnecting = true;
        _reconnectionAttempts = 0;

        try
        {
            while (!IsMonitoring && _isReconnecting && _isRunning && _cancellationTokenSource != null && !_cancellationTokenSource.Token.IsCancellationRequested)
            {
                // Only log every 6 attempts (every minute) to reduce spam
                if (_reconnectionAttempts % 6 == 0)
                {
                    _logger?.LogInformation("Attempting to reconnect to SteamVR...");
                }

                await Task.Delay(TimeSpan.FromSeconds(10), _cancellationTokenSource.Token).ConfigureAwait(false);

                if (!_cancellationTokenSource.Token.IsCancellationRequested && _isReconnecting)
                {
                    _reconnectionAttempts++;
                    _appStateService?.PublishInterfaceConnectionStatuses(AppInterface.VR, ConnectionStatus.Connecting);

                    bool success = TryInitialize();
                    IsMonitoring = success;

                    if (success)
                    {
                        _appStateService?.PublishInterfaceConnectionStatuses(AppInterface.VR, ConnectionStatus.Connected);
                        _isReconnecting = false;
                        _reconnectionAttempts = 0;
                        _logger?.LogInformation("Successfully connected to SteamVR");
                    }
                    else
                    {
                        _appStateService?.PublishInterfaceConnectionStatuses(AppInterface.VR, ConnectionStatus.Error);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Silently handle cancellation - no need to log
        }
        catch (Exception ex)
        {
            // Only log unexpected errors
            _logger?.LogError(ex, "Unexpected error in VR reconnection loop");
        }
        finally
        {
            _isReconnecting = false;
            _reconnectionAttempts = 0;
        }
    }

    private async Task PollVrEvents(CancellationToken cancellationToken)
    {
        var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        HmdMatrix34_t poseMatrix;
        Quaternion quaternion;
        (float yaw, float pitch, float roll) euler;
        (float X, float Y, float Z) position = (0, 0, 0);

        // Action set for updating — ulActionSet refreshed each iteration after reconnect
        var actionSet = new VRActiveActionSet_t
        {
            ulRestrictedToDevice = OpenVR.k_ulInvalidInputValueHandle,
            nPriority = 0
        };
        var actionSetSize = (uint)Marshal.SizeOf(typeof(VRActiveActionSet_t));

        while (_isRunning && !cancellationToken.IsCancellationRequested)
        {
            // Re-fetch vrSystem and actionSetHandle each iteration so reconnections are picked up
            var vrSystem = OpenVR.System;
            if (vrSystem == null)
            {
                await Task.Delay(IdlePollingRateMs, cancellationToken).ConfigureAwait(false);
                continue;
            }

            actionSet.ulActionSet = _actionSetHandle;

            vrSystem.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, 0, poses);

            // Trackers can be connected or reassigned at any time, so re-check the waist role periodically
            if (DateTime.UtcNow >= _nextWaistScan)
            {
                _waistIndex = FindWaistTracker(vrSystem);
                _nextWaistScan = DateTime.UtcNow + WaistScanInterval;
            }

            // Poll SteamVR actions if initialized
            OpenVRActionEvent? actionEvent = null;
            if (_actionsInitialized)
            {
                actionEvent = PollActions(ref actionSet, actionSetSize);
            }

            if (vrSystem.IsTrackedDeviceConnected(OpenVR.k_unTrackedDeviceIndex_Hmd) &&
                poses[OpenVR.k_unTrackedDeviceIndex_Hmd].bPoseIsValid)
            {
                if (!IsMonitoring)
                {
                    _initialDirection = null;
                }
                else
                {
                    poseMatrix = poses[OpenVR.k_unTrackedDeviceIndex_Hmd].mDeviceToAbsoluteTracking;
                    position = (poseMatrix.m3, poseMatrix.m7, poseMatrix.m11);
                    quaternion = GetRotationFromMatrix(poseMatrix);
                    euler = QuaternionToEuler(quaternion);

                    if (_initialDirection == null)
                    {
                        _initialDirection = euler;
                        _logger?.LogInformation($"Initial Direction: {_initialDirection}");
                    }

                    var yawDifference = NormalizeAngleDifference(euler.yaw - _initialDirection.Value.yaw);
                    var verticalInput = 1f;
                    var horizontalInput = Math.Clamp(yawDifference, -1f, 1f);

                    Quaternion? hipRotation = HasWaistTracker && poses[_waistIndex].bPoseIsValid
                        ? GetRotationFromMatrix(poses[_waistIndex].mDeviceToAbsoluteTracking)
                        : null;

                    var turnCmd = euler.roll switch
                    {
                        > 0.6f => OpenVRTurn.Left,
                        < -0.6f => OpenVRTurn.Right,
                        _ => OpenVRTurn.None
                    };

                    // Use action-based input if available, otherwise use values from action polling
                    float rightThumbstickY = actionEvent?.SpeedModifier ?? 0f;
                    float leftThumbstickX = actionEvent?.ManualMovementX ?? 0f;
                    float leftThumbstickY = actionEvent?.ManualMovementY ?? 0f;

                    // Publish to AppStateService for centralized state management
                    _appStateService?.PublishOpenVRData(euler.yaw, euler.pitch, euler.roll, rightThumbstickY);

                    OnDataUpdateReceived?.Invoke(new OpenVRDataEvent
                    {
                        Turn = turnCmd,
                        VerticalAdjustment = verticalInput,
                        HorizontalAdjustment = horizontalInput,
                        Yaw = euler.yaw,
                        Pitch = euler.pitch,
                        Roll = euler.roll,
                        PositionX = position.X,
                        PositionY = position.Y,
                        PositionZ = position.Z,
                        HipRotation = hipRotation,
                        RightThumbstickY = rightThumbstickY,
                        LeftThumbstickX = leftThumbstickX,
                        LeftThumbstickY = leftThumbstickY
                    });

                    // Fire action event if we have one
                    if (actionEvent != null)
                    {
                        OnActionReceived?.Invoke(actionEvent);
                    }
                }
            }

            // Adaptive polling rate: faster when walking mode is active, slower when idle
            var walkingMode = _appStateService?.CurrentWalkingMode ?? WalkingMode.Disabled;
            var pollingRate = walkingMode != WalkingMode.Disabled ? ActivePollingRateMs : IdlePollingRateMs;
            await Task.Delay(pollingRate, cancellationToken).ConfigureAwait(false);
        }
    }

    private bool _loggedActionDebug = false;
    private bool _loggedActionSuccess = false;

    private OpenVRActionEvent? PollActions(ref VRActiveActionSet_t actionSet, uint actionSetSize)
    {
        try
        {
            // Update action state
            var actionSets = new VRActiveActionSet_t[] { actionSet };
            var error = OpenVR.Input.UpdateActionState(actionSets, actionSetSize);
            if (error != EVRInputError.None)
            {
                if (!_loggedActionDebug)
                {
                    _logger?.LogWarning("UpdateActionState failed: {Error}", error);
                    _loggedActionDebug = true;
                }
                return null;
            }

            if (!_loggedActionSuccess)
            {
                _logger?.LogInformation("SteamVR action polling active");
                _loggedActionSuccess = true;
            }

            var actionEvent = new OpenVRActionEvent();

            // Get analog action data for speed modifier (vector1 - we use Y component)
            var analogData = new InputAnalogActionData_t();
            var analogDataSize = (uint)Marshal.SizeOf(typeof(InputAnalogActionData_t));

            if (_speedModifierHandle != 0)
            {
                error = OpenVR.Input.GetAnalogActionData(_speedModifierHandle, ref analogData, analogDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None)
                {
                    if (analogData.bActive)
                    {
                        // Use Y axis for up/down speed modification
                        actionEvent.SpeedModifier = analogData.y;
                    }
                    else if (!_loggedActionDebug)
                    {
                        _logger?.LogWarning("SpeedModifier action not active - check SteamVR bindings");
                        _loggedActionDebug = true;
                    }
                }
                else if (!_loggedActionDebug)
                {
                    _logger?.LogWarning("SpeedModifier GetAnalogActionData failed: {Error}", error);
                    _loggedActionDebug = true;
                }
            }

            // While the speed step button is held, flicking the speed stick steps the speed instead of boosting it.
            var stepHold = new InputDigitalActionData_t();
            var stepHeld = _speedStepHoldHandle != 0
                && OpenVR.Input.GetDigitalActionData(_speedStepHoldHandle, ref stepHold,
                    (uint)Marshal.SizeOf(typeof(InputDigitalActionData_t)), OpenVR.k_ulInvalidInputValueHandle) == EVRInputError.None
                && stepHold is { bActive: true, bState: true };
            // Steps arm only from neutral, so a stick already pushed when the button goes down stays a boost.
            var stick = actionEvent.SpeedModifier;
            if (MathF.Abs(stick) < SpeedStepRelease)
            {
                _speedStepDirection = 0;
            }
            else if (!stepHeld)
            {
                _speedStepDirection = Math.Sign(stick);
            }
            else if (_speedStepDirection == 0 && MathF.Abs(stick) > SpeedStepEnter)
            {
                _speedStepDirection = Math.Sign(stick);
                actionEvent.SpeedStepUpPressed = _speedStepDirection > 0;
                actionEvent.SpeedStepDownPressed = _speedStepDirection < 0;
            }
            if (stepHeld)
                actionEvent.SpeedModifier = 0f;

            // Get analog action data for manual movement (vector2)
            if (_manualMovementHandle != 0)
            {
                error = OpenVR.Input.GetAnalogActionData(_manualMovementHandle, ref analogData, analogDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && analogData.bActive)
                {
                    actionEvent.ManualMovementX = analogData.x;
                    actionEvent.ManualMovementY = analogData.y;
                }
            }

            // Get digital action data for buttons
            var digitalData = new InputDigitalActionData_t();
            var digitalDataSize = (uint)Marshal.SizeOf(typeof(InputDigitalActionData_t));

            if (_toggleWalkingHandle != 0)
            {
                error = OpenVR.Input.GetDigitalActionData(_toggleWalkingHandle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && digitalData.bActive)
                {
                    // bChanged is true only on the frame the button state changes
                    actionEvent.ToggleWalkingPressed = digitalData.bChanged && digitalData.bState;
                    if (actionEvent.ToggleWalkingPressed)
                    {
                        _logger?.LogInformation("SteamVR Action: Toggle Walking pressed");
                    }
                }
            }

            if (_recenterYawHandle != 0)
            {
                error = OpenVR.Input.GetDigitalActionData(_recenterYawHandle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && digitalData.bActive)
                {
                    actionEvent.RecenterYawPressed = digitalData.bChanged && digitalData.bState;
                }
            }

            if (_overrideSpeedUpHandle != 0)
            {
                error = OpenVR.Input.GetDigitalActionData(_overrideSpeedUpHandle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && digitalData.bActive)
                {
                    actionEvent.OverrideSpeedUpPressed = digitalData.bChanged && digitalData.bState;
                }
            }

            if (_overrideSpeedDownHandle != 0)
            {
                error = OpenVR.Input.GetDigitalActionData(_overrideSpeedDownHandle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && digitalData.bActive)
                {
                    actionEvent.OverrideSpeedDownPressed = digitalData.bChanged && digitalData.bState;
                }
            }

            if (_tempSpeedUpHandle != 0)
            {
                error = OpenVR.Input.GetDigitalActionData(_tempSpeedUpHandle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && digitalData.bActive)
                    actionEvent.TempSpeedUpHeld = digitalData.bState;
            }

            if (_tempSpeedDownHandle != 0)
            {
                error = OpenVR.Input.GetDigitalActionData(_tempSpeedDownHandle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && digitalData.bActive)
                    actionEvent.TempSpeedDownHeld = digitalData.bState;
            }

            foreach (var (handle, setter) in new (ulong, Action<bool>)[] {
                (_treadmillEnableHandle,    v => actionEvent.TreadmillEnablePressed    = v),
                (_treadmillPauseHandle,     v => actionEvent.TreadmillPausePressed     = v),
                (_treadmillSpeedUpHandle,   v => actionEvent.TreadmillSpeedUpPressed   = v),
                (_treadmillSlowDownHandle,  v => actionEvent.TreadmillSlowDownPressed  = v),
                (_treadmillInclineUpHandle, v => actionEvent.TreadmillInclineUpPressed = v),
                (_treadmillInclineDownHandle, v => actionEvent.TreadmillInclineDownPressed = v),
            })
            {
                if (handle != 0)
                {
                    error = OpenVR.Input.GetDigitalActionData(handle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                    if (error == EVRInputError.None && digitalData.bActive && digitalData.bChanged && digitalData.bState)
                        setter(true);
                }
            }

            if (_enableDynamicHandle != 0)
            {
                error = OpenVR.Input.GetDigitalActionData(_enableDynamicHandle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && digitalData.bActive && digitalData.bChanged && digitalData.bState)
                    actionEvent.EnableDynamicPressed = true;
            }

            if (_walkingSpeedUpHandle != 0)
            {
                error = OpenVR.Input.GetDigitalActionData(_walkingSpeedUpHandle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && digitalData.bActive && digitalData.bChanged && digitalData.bState)
                    actionEvent.WalkingSpeedUpPressed = true;
            }

            if (_walkingSpeedDownHandle != 0)
            {
                error = OpenVR.Input.GetDigitalActionData(_walkingSpeedDownHandle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && digitalData.bActive && digitalData.bChanged && digitalData.bState)
                    actionEvent.WalkingSpeedDownPressed = true;
            }

            if (_enableOverrideHandle != 0)
            {
                error = OpenVR.Input.GetDigitalActionData(_enableOverrideHandle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && digitalData.bActive && digitalData.bChanged && digitalData.bState)
                    actionEvent.EnableOverridePressed = true;
            }

            if (_swapWalkingModeHandle != 0)
            {
                error = OpenVR.Input.GetDigitalActionData(_swapWalkingModeHandle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                if (error == EVRInputError.None && digitalData.bActive && digitalData.bChanged && digitalData.bState)
                    actionEvent.SwapWalkingModePressed = true;
            }

            foreach (var (handle, index) in new[] {
                (_preset1Handle, 1), (_preset2Handle, 2), (_preset3Handle, 3), (_preset4Handle, 4) })
            {
                if (handle != 0)
                {
                    error = OpenVR.Input.GetDigitalActionData(handle, ref digitalData, digitalDataSize, OpenVR.k_ulInvalidInputValueHandle);
                    if (error == EVRInputError.None && digitalData.bActive && digitalData.bChanged && digitalData.bState)
                    {
                        switch (index)
                        {
                            case 1: actionEvent.Preset1Pressed = true; break;
                            case 2: actionEvent.Preset2Pressed = true; break;
                            case 3: actionEvent.Preset3Pressed = true; break;
                            case 4: actionEvent.Preset4Pressed = true; break;
                        }
                    }
                }
            }

            return actionEvent;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error polling SteamVR actions");
            return null;
        }
    }

    private static float NormalizeAngleDifference(float angle)
    {
        while (angle > Math.PI) angle -= 2 * (float)Math.PI;
        while (angle < -Math.PI) angle += 2 * (float)Math.PI;
        return angle;
    }

    private static (float yaw, float pitch, float roll) QuaternionToEuler(Quaternion q)
    {
        q = NormalizeQuaternion(q);

        var yaw = (float)Math.Atan2(2.0f * (q.Y * q.W + q.X * q.Z), 1.0f - 2.0f * (q.X * q.X + q.Y * q.Y));
        var sinp = 2.0f * (q.W * q.X - q.Z * q.Y);
        var pitch = Math.Abs(sinp) >= 1 ? (float)Math.CopySign(Math.PI / 2, sinp) : (float)Math.Asin(sinp);
        var roll = (float)Math.Atan2(2.0f * (q.W * q.Z + q.X * q.Y), 1.0f - 2.0f * (q.X * q.X + q.Z * q.Z));

        return (yaw, pitch, roll);
    }

    private static Quaternion NormalizeQuaternion(Quaternion q)
    {
        var length = (float)Math.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
        return new Quaternion(q.X / length, q.Y / length, q.Z / length, q.W / length);
    }

    private static Quaternion GetRotationFromMatrix(HmdMatrix34_t matrix)
    {
        var w = (float)Math.Sqrt(Math.Max(0, 1 + matrix.m0 + matrix.m5 + matrix.m10)) / 2;
        var x = (float)Math.Sqrt(Math.Max(0, 1 + matrix.m0 - matrix.m5 - matrix.m10)) / 2;
        var y = (float)Math.Sqrt(Math.Max(0, 1 - matrix.m0 + matrix.m5 - matrix.m10)) / 2;
        var z = (float)Math.Sqrt(Math.Max(0, 1 - matrix.m0 - matrix.m5 + matrix.m10)) / 2;
        x = (float)Math.CopySign(x, matrix.m9 - matrix.m6);
        y = (float)Math.CopySign(y, matrix.m2 - matrix.m8);
        z = (float)Math.CopySign(z, matrix.m4 - matrix.m1);

        return new Quaternion(x, y, z, w);
    }

    /// <summary>
    /// Gets information about connected controllers
    /// </summary>
    public ControllerInfo GetControllerInfo()
    {
        var info = new ControllerInfo();

        if (!IsMonitoring || OpenVR.System == null)
            return info;

        try
        {
            // Find left and right controller indices
            for (uint i = 0; i < OpenVR.k_unMaxTrackedDeviceCount; i++)
            {
                var deviceClass = OpenVR.System.GetTrackedDeviceClass(i);
                if (deviceClass != ETrackedDeviceClass.Controller)
                    continue;

                var role = OpenVR.System.GetControllerRoleForTrackedDeviceIndex(i);
                var controllerType = GetStringProperty(i, ETrackedDeviceProperty.Prop_ControllerType_String);
                var modelNumber = GetStringProperty(i, ETrackedDeviceProperty.Prop_ModelNumber_String);
                var renderModel = GetStringProperty(i, ETrackedDeviceProperty.Prop_RenderModelName_String);

                if (role == ETrackedControllerRole.LeftHand)
                {
                    info.LeftControllerType = controllerType;
                    info.LeftModelNumber = modelNumber;
                    info.LeftRenderModel = renderModel;
                    info.LeftConnected = true;
                }
                else if (role == ETrackedControllerRole.RightHand)
                {
                    info.RightControllerType = controllerType;
                    info.RightModelNumber = modelNumber;
                    info.RightRenderModel = renderModel;
                    info.RightConnected = true;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to get controller info");
        }

        return info;
    }

    /// <summary>
    /// Finds the tracker assigned the Waist role in SteamVR's Manage Trackers (also set by SlimeVR's driver).
    /// </summary>
    private uint FindWaistTracker(CVRSystem vrSystem)
    {
        if (OpenVR.Settings == null)
            return OpenVR.k_unTrackedDeviceIndexInvalid;

        var role = new System.Text.StringBuilder(64);
        for (uint i = 0; i < OpenVR.k_unMaxTrackedDeviceCount; i++)
        {
            if (vrSystem.GetTrackedDeviceClass(i) != ETrackedDeviceClass.GenericTracker || !vrSystem.IsTrackedDeviceConnected(i))
                continue;

            var deviceType = GetStringProperty(i, ETrackedDeviceProperty.Prop_RegisteredDeviceType_String);
            if (string.IsNullOrEmpty(deviceType))
                continue;

            var error = EVRSettingsError.None;
            role.Clear();
            OpenVR.Settings.GetString(OpenVR.k_pch_Trackers_Section, "/devices/" + deviceType, role, (uint)role.Capacity, ref error);
            if (error == EVRSettingsError.None && role.ToString() == WaistTrackerRole)
                return i;
        }

        return OpenVR.k_unTrackedDeviceIndexInvalid;
    }

    private string GetStringProperty(uint deviceIndex, ETrackedDeviceProperty prop)
    {
        var error = ETrackedPropertyError.TrackedProp_Success;
        var buffer = new System.Text.StringBuilder(256);
        OpenVR.System.GetStringTrackedDeviceProperty(deviceIndex, prop, buffer, 256, ref error);
        return error == ETrackedPropertyError.TrackedProp_Success ? buffer.ToString() : string.Empty;
    }

    private void ReleaseUnmanagedResources()
    {
        _cancellationTokenSource?.Cancel();
        _cancellationTokenSource = null;
        OpenVR.Shutdown();
    }

    private void Dispose(bool disposing)
    {
        ReleaseUnmanagedResources();
        if (disposing) _cancellationTokenSource?.Dispose();
    }
}