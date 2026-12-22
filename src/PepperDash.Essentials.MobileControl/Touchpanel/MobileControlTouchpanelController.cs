using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro;
using Crestron.SimplSharpPro.DeviceSupport;
using Crestron.SimplSharpPro.UC;
using Crestron.SimplSharpPro.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.DeviceInfo;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Core.UI;
using Feedback = PepperDash.Essentials.Core.Feedback;
using IPAddress = System.Net.IPAddress;

namespace PepperDash.Essentials.Touchpanel
{
    /// <summary>
    /// Mobile Control touchpanel controller that provides app control, Zoom integration, 
    /// and mobile control functionality for Crestron touchpanels.
    /// </summary>
    public class MobileControlTouchpanelController : TouchpanelBase, IHasFeedback, ITswAppControl, ITswZoomControl, ITswSetupControl, ILevelControls, IDeviceInfoProvider, IMobileControlCrestronTouchpanelController, ITheme, ICommunicationMonitor
    {
        private readonly MobileControlTouchpanelProperties localConfig;
        private IMobileControlRoomMessenger _bridge;

        /// <summary>
        /// Gets the CommunicationMonitor tracking the panel's online/offline state, so the panel
        /// shows up on the Health page like any other monitored device.
        /// </summary>
        public StatusMonitorBase CommunicationMonitor { get; private set; }

        /// <summary>
        /// Stands in for the real monitor when no panel object was supplied, so consumers of
        /// <see cref="ICommunicationMonitor"/> never see a null monitor.
        /// </summary>
        private sealed class NullCommunicationMonitor : StatusMonitorBase
        {
            public NullCommunicationMonitor(IKeyed parent) : base(parent, 120000, 300000)
            {
                Status = MonitorStatus.InError;
                Message = "Panel is not initialized";
            }

            public override void Start() { }
            public override void Stop() { }
        }

        private const string CacheBusterParamName = "cb";

        // The 1080 (TsxBase) extenders derive from the x70 ones, so both families share these types.
        // The model-specific x70 subclasses return the same objects as TswXX70Base does.
        private Tswxx70ApplicationControlReservedSigs AppControl => Panel switch
        {
            TswXX70Base x70 => x70.ExtenderApplicationControlReservedSigs,
            TsxBase tsx => tsx.ExtenderApplicationControlReservedSigs,
            _ => null
        };

        private Tswxx70ButtonToolbarReservedSigs ButtonToolbar => Panel switch
        {
            TswXX70Base x70 => x70.ExtenderButtonToolbarReservedSigs,
            TsxBase tsx => tsx.ExtenderButtonToolbarReservedSigs,
            _ => null
        };

        // x70 panels have their toolbar managed unless configured otherwise; 1080 panels are left alone
        private PanelButtonToolbarMode ToolbarMode =>
            PanelButtonToolbarPolicy.GetMode(localConfig.PanelButtonToolbar, Panel is TswXX70Base);

        // Null when the panel has no way to open its setup screen
        private Action _enterSetup;

        /// <inheritdoc />
        public bool EnterSetupSupported => _enterSetup != null;

        private const string BrightnessKey = "brightness";
        private const string VolumeKey = "volume";

        /// <summary>
        /// The panel's own screen brightness and speaker volume. Empty on panels without them.
        /// </summary>
        public Dictionary<string, IBasicVolumeWithFeedback> LevelControlPoints { get; } =
            new Dictionary<string, IBasicVolumeWithFeedback>();

        private string _appUrl;

        /// <summary>
        /// Gets or sets the AppUrlFeedback
        /// </summary>
        public StringFeedback AppUrlFeedback { get; private set; }

        private readonly StringFeedback QrCodeUrlFeedback;
        private readonly StringFeedback McServerUrlFeedback;
        private readonly StringFeedback UserCodeFeedback;

        private string _customLogoUrlLightBkgnd;
        private string _customLogoUrlDarkBkgnd;

        /// <summary>
        /// Gets the CustomLogoUrlLightBkgndFeedback. Reports the absolute URL of the room's custom logo
        /// meant to be displayed on a light background (as configured on the room device via
        /// <see cref="IEssentialsRoom.LogoUrlLightBkgnd"/>, served from the program's own slot-specific
        /// logo folder), or an empty string if none is configured.
        /// </summary>
        public StringFeedback CustomLogoUrlLightBkgndFeedback { get; private set; }

        /// <summary>
        /// Gets the CustomLogoUrlDarkBkgndFeedback. Reports the absolute URL of the room's custom logo
        /// meant to be displayed on a dark background (as configured on the room device via
        /// <see cref="IEssentialsRoom.LogoUrlDarkBkgnd"/>, served from the program's own slot-specific
        /// logo folder), or an empty string if none is configured.
        /// </summary>
        public StringFeedback CustomLogoUrlDarkBkgndFeedback { get; private set; }

        private readonly BoolFeedback _appOpenFeedback;

        /// <summary>
        /// Gets feedback indicating whether an application is currently open on the touchpanel.
        /// </summary>
        public BoolFeedback AppOpenFeedback => _appOpenFeedback;

        private readonly BoolFeedback _zoomIncomingCallFeedback;

        /// <summary>
        /// Gets feedback indicating whether there is an incoming Zoom call.
        /// </summary>
        public BoolFeedback ZoomIncomingCallFeedback => _zoomIncomingCallFeedback;

        private readonly BoolFeedback _zoomInCallFeedback;

        /// <summary>
        /// Event that is raised when device information changes.
        /// </summary>
        public event DeviceInfoChangeHandler DeviceInfoChanged;

        /// <summary>
        /// Gets feedback indicating whether a Zoom call is currently active.
        /// </summary>
        public BoolFeedback ZoomInCallFeedback => _zoomInCallFeedback;

        /// <summary>
        /// Gets or sets the Feedbacks
        /// </summary>
        public FeedbackCollection<Feedback> Feedbacks { get; private set; }

        /// <summary>
        /// Gets or sets the ZoomFeedbacks
        /// </summary>
        public FeedbackCollection<Feedback> ZoomFeedbacks { get; private set; }

        /// <summary>
        /// Gets the default room key for this touchpanel controller.
        /// </summary>
        public string DefaultRoomKey => _config.DefaultRoomKey;

        /// <summary>
        /// Gets a value indicating whether to use direct server communication.
        /// </summary>
        public bool UseDirectServer => localConfig.UseDirectServer;

        /// <summary>
        /// Gets a value indicating whether this touchpanel acts as a Zoom Room controller.
        /// </summary>
        public bool ZoomRoomController => localConfig.ZoomRoomController;

        /// <summary>
        /// Gets the current theme for the touchpanel interface.
        /// </summary>
        public string Theme => localConfig.Theme;

        /// <summary>
        /// Gets or sets the ThemeFeedback
        /// </summary>
        public StringFeedback ThemeFeedback { get; private set; }

        /// <summary>
        /// Gets device information including MAC address and IP address.
        /// </summary>
        public DeviceInfo DeviceInfo => new DeviceInfo();

        /// <summary>
        /// Gets the list of connected IPs for this IpId
        /// </summary>
        public ReadOnlyCollection<ConnectedIpInformation> ConnectedIps => Panel.ConnectedIpList;

        private readonly IPAddress csIpAddress;

        private readonly IPAddress csSubnetMask;


        /// <summary>
        /// Initializes a new instance of the MobileControlTouchpanelController class.
        /// </summary>
        /// <param name="key">The unique key identifier for this touchpanel controller.</param>
        /// <param name="name">The friendly name for this touchpanel controller.</param>
        /// <param name="panel">The touchpanel hardware device.</param>
        /// <param name="config">The configuration properties for this controller.</param>
        public MobileControlTouchpanelController(string key, string name, BasicTriListWithSmartObject panel, MobileControlTouchpanelProperties config) : base(key, name, panel, config)
        {
            localConfig = config;

            CommunicationMonitor = panel != null
                ? new CrestronGenericBaseCommunicationMonitor(this, panel, 120000, 300000)
                : new NullCommunicationMonitor(this);

            AddPostActivationAction(SubscribeForMobileControlUpdates);

            ThemeFeedback = new StringFeedback($"{Key}-theme", () => Theme);
            AppUrlFeedback = new StringFeedback($"{Key}-appUrl", () => _appUrl);
            QrCodeUrlFeedback = new StringFeedback($"{Key}-qrCodeUrl", () => _bridge?.QrCodeUrl);
            McServerUrlFeedback = new StringFeedback($"{Key}-mcServerUrl", () => _bridge?.McServerUrl);
            UserCodeFeedback = new StringFeedback($"{Key}-userCode", () => _bridge?.UserCode);
            CustomLogoUrlLightBkgndFeedback = new StringFeedback($"{Key}-customLogoUrlLightBkgnd", () => _customLogoUrlLightBkgnd);
            CustomLogoUrlDarkBkgndFeedback = new StringFeedback($"{Key}-customLogoUrlDarkBkgnd", () => _customLogoUrlDarkBkgnd);

            _appOpenFeedback = new BoolFeedback($"{Key}-appOpen", () =>
            {
                if (Panel is TswX60BaseClass tsX60)
                {
                    Debug.LogMessage(Serilog.Events.LogEventLevel.Verbose, this, $"x60 sending {tsX60.ExtenderApplicationControlReservedSigs.HideOpenApplicationFeedback.BoolValue}");
                    return !tsX60.ExtenderApplicationControlReservedSigs.HideOpenApplicationFeedback.BoolValue;
                }

                var appControl = AppControl;

                if (appControl != null)
                {
                    Debug.LogMessage(Serilog.Events.LogEventLevel.Verbose, this, $"sending {appControl.HideOpenedApplicationFeedback.BoolValue}");
                    return !appControl.HideOpenedApplicationFeedback.BoolValue;
                }

                return false;
            });

            _zoomIncomingCallFeedback = new BoolFeedback($"{Key}-zoomIncomingCall", () =>
            {
                if (Panel is TswX60WithZoomRoomAppReservedSigs tsX60)
                {
                    return tsX60.ExtenderZoomRoomAppReservedSigs.ZoomRoomIncomingCallFeedback.BoolValue;
                }

                if (Panel is TswXX70Base tsX70)
                {
                    return tsX70.ExtenderZoomRoomAppReservedSigs.ZoomRoomIncomingCallFeedback.BoolValue;
                }

                return false;
            });

            _zoomInCallFeedback = new BoolFeedback($"{Key}-zoomInCall", () =>
            {
                if (Panel is TswX60WithZoomRoomAppReservedSigs tsX60)
                {
                    return tsX60.ExtenderZoomRoomAppReservedSigs.ZoomRoomActiveFeedback.BoolValue;
                }

                if (Panel is TswXX70Base tsX70)
                {
                    return tsX70.ExtenderZoomRoomAppReservedSigs.ZoomRoomActiveFeedback.BoolValue;
                }

                return false;
            });

            Feedbacks = new FeedbackCollection<Feedback>
            {
                AppUrlFeedback, QrCodeUrlFeedback, McServerUrlFeedback, UserCodeFeedback, CustomLogoUrlLightBkgndFeedback, CustomLogoUrlDarkBkgndFeedback
            };

            // 1080 panels have no Zoom Room app extender, so there's no call state to report
            ZoomFeedbacks = Panel is TsxBase
                ? new FeedbackCollection<Feedback> { AppOpenFeedback }
                : new FeedbackCollection<Feedback> { AppOpenFeedback, _zoomInCallFeedback, _zoomIncomingCallFeedback };

            RegisterForExtenders();

            try
            {
                var csAdapterId = CrestronEthernetHelper.GetAdapterdIdForSpecifiedAdapterType(EthernetAdapterType.EthernetCSAdapter);
                var csSubnetMask = CrestronEthernetHelper.GetEthernetParameter(CrestronEthernetHelper.ETHERNET_PARAMETER_TO_GET.GET_CURRENT_IP_MASK, csAdapterId);
                var csIpAddress = CrestronEthernetHelper.GetEthernetParameter(CrestronEthernetHelper.ETHERNET_PARAMETER_TO_GET.GET_CURRENT_IP_ADDRESS, csAdapterId);

                this.csSubnetMask = IPAddress.Parse(csSubnetMask);
                this.csIpAddress = IPAddress.Parse(csIpAddress);
            }
            catch (ArgumentException)
            {
                Debug.LogInformation("This processor does not have a CS LAN", this);
            }
            catch (InvalidOperationException)
            {
                Debug.LogInformation("This processor does not have a CS LAN", this);
            }
            catch (Exception ex)
            {
                Debug.LogError($"Unexpected exception when checking CS LAN: {ex}", this);
            }
        }

        /// <summary>
        /// Updates the theme setting for this touchpanel controller and persists the change to configuration.
        /// </summary>
        /// <param name="theme">The new theme identifier to apply.</param>
        /// <summary>
        /// UpdateTheme method
        /// </summary>
        public void UpdateTheme(string theme)
        {
            localConfig.Theme = theme;

            var props = JToken.FromObject(localConfig);

            var deviceConfig = ConfigReader.ConfigObject.Devices.FirstOrDefault((d) => d.Key == Key);

            if (deviceConfig == null) { return; }

            deviceConfig.Properties = props;

            ConfigWriter.UpdateDeviceConfig(deviceConfig);
        }

        private void RegisterForExtenders()
        {
            RegisterSystemExtender();
            RegisterLevelControls();

            if (Panel is TswXX70Base || Panel is TsxBase)
            {
                RegisterAppControlExtender();
                RegisterButtonToolbarExtender();
            }

            if (Panel is TswXX70Base x70Panel)
            {
                x70Panel.ExtenderZoomRoomAppReservedSigs.DeviceExtenderSigChange += (e, a) =>
                {
                    this.LogVerbose("X70 Zoom Room App Device Extender args: {event}:{sig}:{type}:{boolValue}:{ushortValue}:{stringValue}", a.Event, a.Sig, a.Sig.Type, a.Sig.BoolValue, a.Sig.UShortValue, a.Sig.StringValue);

                    if (a.Sig.Number == x70Panel.ExtenderZoomRoomAppReservedSigs.ZoomRoomIncomingCallFeedback.Number)
                    {
                        ZoomIncomingCallFeedback.FireUpdate();
                    }
                    else if (a.Sig.Number == x70Panel.ExtenderZoomRoomAppReservedSigs.ZoomRoomActiveFeedback.Number)
                    {
                        ZoomInCallFeedback.FireUpdate();
                    }
                };


                x70Panel.ExtenderEthernetReservedSigs.DeviceExtenderSigChange += (e, a) =>
                {
                    DeviceInfo.MacAddress = x70Panel.ExtenderEthernetReservedSigs.MacAddressFeedback.StringValue;
                    DeviceInfo.IpAddress = x70Panel.ExtenderEthernetReservedSigs.IpAddressFeedback.StringValue;

                    this.LogDebug("MAC: {macAddress} IP: {ipAddress}", DeviceInfo.MacAddress, DeviceInfo.IpAddress);

                    var handler = DeviceInfoChanged;

                    if (handler == null)
                    {
                        return;
                    }

                    handler(this, new DeviceInfoEventArgs(DeviceInfo));
                };

                x70Panel.ExtenderZoomRoomAppReservedSigs.Use();
                x70Panel.ExtenderEthernetReservedSigs.Use();

                return;
            }

            if (Panel is TswX60WithZoomRoomAppReservedSigs x60withZoomApp)
            {
                x60withZoomApp.ExtenderApplicationControlReservedSigs.DeviceExtenderSigChange += (e, a) =>
                {
                    this.LogVerbose("X60 App Control Device Extender args: {event}:{sig}:{type}:{boolValue}:{ushortValue}:{stringValue}", a.Event, a.Sig, a.Sig.Type, a.Sig.BoolValue, a.Sig.UShortValue, a.Sig.StringValue);

                    if (a.Sig.Number == x60withZoomApp.ExtenderApplicationControlReservedSigs.HideOpenApplicationFeedback.Number)
                    {
                        AppOpenFeedback.FireUpdate();
                    }
                };
                x60withZoomApp.ExtenderZoomRoomAppReservedSigs.DeviceExtenderSigChange += (e, a) =>
                {
                    this.LogVerbose("X60 Zoom Room App Device Extender args: {event}:{sig}:{type}:{boolValue}:{ushortValue}:{stringValue}", a.Event, a.Sig, a.Sig.Type, a.Sig.BoolValue, a.Sig.UShortValue, a.Sig.StringValue);

                    if (a.Sig.Number == x60withZoomApp.ExtenderZoomRoomAppReservedSigs.ZoomRoomIncomingCallFeedback.Number)
                    {
                        ZoomIncomingCallFeedback.FireUpdate();
                    }
                    else if (a.Sig.Number == x60withZoomApp.ExtenderZoomRoomAppReservedSigs.ZoomRoomActiveFeedback.Number)
                    {
                        ZoomInCallFeedback.FireUpdate();
                    }
                };

                x60withZoomApp.ExtenderEthernetReservedSigs.DeviceExtenderSigChange += (e, a) =>
                {
                    DeviceInfo.MacAddress = x60withZoomApp.ExtenderEthernetReservedSigs.MacAddressFeedback.StringValue;
                    DeviceInfo.IpAddress = x60withZoomApp.ExtenderEthernetReservedSigs.IpAddressFeedback.StringValue;

                    this.LogDebug("MAC: {macAddress} IP: {ipAddress}", DeviceInfo.MacAddress, DeviceInfo.IpAddress);

                    var handler = DeviceInfoChanged;

                    if (handler == null)
                    {
                        return;
                    }

                    handler(this, new DeviceInfoEventArgs(DeviceInfo));
                };

                x60withZoomApp.ExtenderZoomRoomAppReservedSigs.Use();
                x60withZoomApp.ExtenderApplicationControlReservedSigs.Use();
                x60withZoomApp.ExtenderEthernetReservedSigs.Use();
            }
        }

        /// <summary>
        /// Finds the panel's system extender, which opens the setup screen. Each family has its own type.
        /// </summary>
        private void RegisterSystemExtender()
        {
            try
            {
                switch (Panel)
                {
                    case TswXX70Base x70:
                        x70.ExtenderSystemReservedSigs.Use();
                        _enterSetup = x70.ExtenderSystemReservedSigs.EnterSetup;
                        break;

                    case TsxBase tsx:
                        tsx.ExtenderSystemReservedSigs.Use();
                        _enterSetup = tsx.ExtenderSystemReservedSigs.EnterSetup;
                        break;

                    case Dge100 dge:
                        dge.ExtenderSystemReservedSigs.Use();
                        _enterSetup = dge.ExtenderSystemReservedSigs.EnterSetup;
                        break;

                    // x50 and x60. TouchpanelBase has already called Use() on this extender
                    case TswFt5ButtonSystem tsw:
                        _enterSetup = tsw.ExtenderSystemReservedSigs.EnterSetup;
                        break;
                }
            }
            catch (Exception ex)
            {
                this.LogWarning("Entering panel setup is unavailable: {message}", ex.Message);
                this.LogDebug(ex, "Stack Trace: ");
            }
        }

        /// <inheritdoc />
        public void EnterSetup()
        {
            if (_enterSetup == null)
            {
                this.LogWarning("This panel does not support entering setup");
                return;
            }

            _enterSetup();
        }

        /// <summary>
        /// Builds the panel's brightness and volume levels. The system extender types differ between
        /// the x70 and 1080 families, though their signals have the same names.
        /// </summary>
        private void RegisterLevelControls()
        {
            try
            {
                switch (Panel)
                {
                    case TswXX70Base x70:
                    {
                        var system = x70.ExtenderSystemReservedSigs;

                        AddBrightness(system,
                            () => system.LcdBrightnessFeedback.UShortValue,
                            level =>
                            {
                                LogBrightnessRequest(level, system.LcdBrightnessFeedback.UShortValue,
                                    system.LcdBrightnessAutoOnFeedback.BoolValue);
                                system.LcdBrightness.UShortValue = level;
                            },
                            press => system.LcdBrightnessUp.BoolValue = press,
                            press => system.LcdBrightnessDown.BoolValue = press);

                        AddVolume(x70.ExtenderAudioReservedSigs);
                        break;
                    }

                    case TsxBase tsx:
                    {
                        var system = tsx.ExtenderSystemReservedSigs;

                        AddBrightness(system,
                            () => system.LcdBrightnessFeedback.UShortValue,
                            level =>
                            {
                                LogBrightnessRequest(level, system.LcdBrightnessFeedback.UShortValue,
                                    system.LcdBrightnessAutoOnFeedback.BoolValue);
                                system.LcdBrightness.UShortValue = level;
                            },
                            press => system.LcdBrightnessUp.BoolValue = press,
                            press => system.LcdBrightnessDown.BoolValue = press);

                        AddVolume(tsx.ExtenderAudioReservedSigs);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                this.LogWarning("Panel brightness and volume are unavailable: {message}", ex.Message);
                this.LogDebug(ex, "Stack Trace: ");
            }
        }

        private void AddBrightness(DeviceExtender system, Func<ushort> getLevel, Action<ushort> setLevel,
            Action<bool> raise, Action<bool> lower)
        {
            // RegisterSystemExtender has already called Use() on this extender
            AddLevel(system, new PanelLevelControl(BrightnessKey, "Brightness", getLevel, setLevel, raise, lower));
        }

        private void LogBrightnessRequest(ushort requested, ushort reported, bool autoBrightnessOn)
        {
            this.LogDebug("Setting brightness to {requested}. Panel reports {reported}, automatic brightness on: {autoBrightnessOn}",
                requested, reported, autoBrightnessOn);
        }

        private void AddVolume(TsxCcsUcCodec100AudioReservedSigs audio)
        {
            audio.Use();

            AddLevel(audio, new PanelLevelControl(VolumeKey, "Volume",
                () => audio.AllAudioVolumeFeedback.UShortValue,
                level => audio.AllAudioVolume.UShortValue = level,
                press => audio.AllAudioVolumeUp.BoolValue = press,
                press => audio.AllAudioVolumeDown.BoolValue = press,
                () => audio.AllAudioOffFeedback.BoolValue,
                mute =>
                {
                    if (mute) audio.AllAudioOff();
                    else audio.AllAudioOn();
                }));
        }

        private void AddLevel(DeviceExtender extender, PanelLevelControl level)
        {
            LevelControlPoints.Add(level.Key, level);

            extender.DeviceExtenderSigChange += (e, a) =>
            {
                this.LogVerbose("{level} extender args: {event}:{sig}:{type}:{boolValue}:{ushortValue}",
                    level.Name, a.Event, a.Sig.Number, a.Sig.Type, a.Sig.BoolValue, a.Sig.UShortValue);

                level.Update();
            };
        }

        private void RegisterAppControlExtender()
        {
            var appControl = AppControl;

            appControl.DeviceExtenderSigChange += (e, a) =>
            {
                this.LogVerbose("App Control Device Extender args: {event}:{sig}:{type}:{boolValue}:{ushortValue}:{stringValue}", a.Event, a.Sig, a.Sig.Type, a.Sig.BoolValue, a.Sig.UShortValue, a.Sig.StringValue);

                UpdateZoomFeedbacks();
                UpdateButtonToolbarForAppState();
            };

            appControl.Use();
        }

        private void RegisterButtonToolbarExtender()
        {
            // An unmanaged 1080 toolbar isn't registered at all
            if (Panel is TsxBase && ToolbarMode == PanelButtonToolbarMode.Unmanaged) return;

            var toolbar = ButtonToolbar;

            toolbar.DeviceExtenderSigChange += (o, a) =>
            {
                this.LogVerbose("Button Toolbar Device Extender args: {event}:{sig}:{name}:{type}:{boolValue}:{ushortValue}:{stringValue}", a.Event, a.Sig, a.Sig.Name, a.Sig.Type, a.Sig.BoolValue, a.Sig.UShortValue, a.Sig.StringValue);
            };

            toolbar.Use();
        }

        private void InitializeButtonToolbar()
        {
            if (!(Panel is TswXX70Base) && !(Panel is TsxBase)) return;

            switch (ToolbarMode)
            {
                case PanelButtonToolbarMode.Default:
                    this.LogDebug("setting buttons off");

                    var toolbar = ButtonToolbar;

                    toolbar.Button1Off();
                    toolbar.Button3Off();
                    toolbar.Button4Off();
                    toolbar.Button5Off();
                    toolbar.Button6Off();
                    break;

                case PanelButtonToolbarMode.Configured:
                    UpdateButtonToolbarForAppState();
                    break;
            }
        }

        private void UpdateButtonToolbarForAppState()
        {
            var mode = ToolbarMode;

            if (mode == PanelButtonToolbarMode.Unmanaged) return;

            var appOpen = !AppControl.HideOpenedApplicationFeedback.BoolValue;
            var state = PanelButtonToolbarPolicy.Resolve(localConfig.PanelButtonToolbar, appOpen);
            var toolbar = ButtonToolbar;

            if (state.Visible) toolbar.ShowButtonToolbar(); else toolbar.HideButtonToolbar();
            if (state.Button2) toolbar.Button2On(); else toolbar.Button2Off();

            // The default behavior only drives visibility and button 2 when the application state changes
            if (mode == PanelButtonToolbarMode.Default) return;

            if (state.Button1) toolbar.Button1On(); else toolbar.Button1Off();
            if (state.Button3) toolbar.Button3On(); else toolbar.Button3Off();
            if (state.Button4) toolbar.Button4On(); else toolbar.Button4Off();
            if (state.Button5) toolbar.Button5On(); else toolbar.Button5Off();
            if (state.Button6) toolbar.Button6On(); else toolbar.Button6Off();
        }

        /// <summary>
        /// Performs custom activation setup for the touchpanel controller, including 
        /// registering messengers and linking to mobile control.
        /// </summary>
        /// <returns>True if activation was successful; otherwise, false.</returns>
        /// <summary>
        /// CustomActivate method
        /// </summary>
        protected override bool CustomActivate()
        {
            CommunicationMonitor.Start();

            var appMessenger = new ITswAppControlMessenger($"appControlMessenger-{Key}", $"/device/{Key}", this);

            var zoomMessenger = new ITswZoomControlMessenger($"zoomControlMessenger-{Key}", $"/device/{Key}", this);

            var themeMessenger = new ThemeMessenger($"themeMessenger-{Key}", $"/device/{Key}", this);

            var mc = DeviceManager.AllDevices.OfType<IMobileControl>().FirstOrDefault();

            if (mc == null)
            {
                return base.CustomActivate();
            }

            var hasZoomRoomApp = Panel is TswXX70Base || Panel is TswX60WithZoomRoomAppReservedSigs;

            if (hasZoomRoomApp || Panel is TsxBase)
            {
                mc.AddDeviceMessenger(appMessenger);
            }

            // Not added for 1080 panels, which would report a call state they can't read
            if (hasZoomRoomApp)
            {
                mc.AddDeviceMessenger(zoomMessenger);
            }

            mc.AddDeviceMessenger(themeMessenger);

            // Added for every panel, so the UI can read whether setup is supported
            mc.AddDeviceMessenger(new ITswSetupControlMessenger($"setupControlMessenger-{Key}", $"/device/{Key}", this));

            return base.CustomActivate();
        }

        /// <summary>
        /// Handles device extender signal changes for system reserved signals.
        /// </summary>
        /// <param name="currentDeviceExtender">The device extender that generated the signal change.</param>
        /// <param name="args">The signal event arguments containing the changed signal information.</param>
        protected override void ExtenderSystemReservedSigs_DeviceExtenderSigChange(DeviceExtender currentDeviceExtender, SigEventArgs args)
        {
            this.LogVerbose("System Device Extender args: {event}:{sig}", args.Event, args.Sig);
        }

        /// <summary>
        /// Sets up the panel drivers and signal mappings for the specified room.
        /// </summary>
        /// <param name="roomKey">The room key to configure the panel drivers for.</param>
        protected override void SetupPanelDrivers(string roomKey)
        {
            AppUrlFeedback.LinkInputSig(Panel.StringInput[1]);
            QrCodeUrlFeedback.LinkInputSig(Panel.StringInput[2]);
            McServerUrlFeedback.LinkInputSig(Panel.StringInput[3]);
            UserCodeFeedback.LinkInputSig(Panel.StringInput[4]);
            CustomLogoUrlLightBkgndFeedback.LinkInputSig(Panel.StringInput[5]);
            CustomLogoUrlDarkBkgndFeedback.LinkInputSig(Panel.StringInput[6]);

            Panel.IpInformationChange -= Panel_IpInformationChange;
            Panel.IpInformationChange += Panel_IpInformationChange;

            Panel.OnlineStatusChange -= Panel_OnlineChange;
            Panel.OnlineStatusChange += Panel_OnlineChange;
        }

        /// <summary>
        /// Stops the CommunicationMonitor on deactivation.
        /// </summary>
        /// <returns>True if deactivation was successful; otherwise, false.</returns>
        public override bool Deactivate()
        {
            CommunicationMonitor.Stop();

            return base.Deactivate();
        }

        private void Panel_OnlineChange(GenericBase sender, OnlineOfflineEventArgs args)
        {
            try
            {
                if (!args.DeviceOnLine)
                {
                    this.LogInformation("panel is offline");
                    return;
                }

                this.LogDebug("panel is online");

                UpdateFeedbacks();

                foreach (var level in LevelControlPoints.Values.OfType<PanelLevelControl>()) level.Update();

                Panel.StringInput[1].StringValue = _appUrl;
                Panel.StringInput[2].StringValue = QrCodeUrlFeedback.StringValue;
                Panel.StringInput[3].StringValue = McServerUrlFeedback.StringValue;
                Panel.StringInput[4].StringValue = UserCodeFeedback.StringValue;
                Panel.StringInput[5].StringValue = CustomLogoUrlLightBkgndFeedback.StringValue;
                Panel.StringInput[6].StringValue = CustomLogoUrlDarkBkgndFeedback.StringValue;

                InitializeButtonToolbar();

                SendUrlToPanel();
            }
            catch (Exception ex)
            {
                this.LogError("Exception in panel online: {message}", ex.Message);
                this.LogDebug(ex, "Stack Trace: ");
            }
        }

        private void SendUrlToPanel()
        {
            // Mint a fresh cache buster on every send. Some panels hold on to a cached copy of the app
            // and won't re-download it unless the URL they're handed is different from the last one.
            var appUrl = GetUrlWithCacheBuster(ResolveAppUrlHost(_appUrl));

            this.LogInformation("Sending {appUrl} on join 1", appUrl);

            _appUrl = appUrl;

            Panel.StringInput[1].StringValue = appUrl;

            AppUrlFeedback.FireUpdate();
        }

        private void Panel_IpInformationChange(GenericBase sender, ConnectedIpEventArgs args)
        {
            if (args.Connected)
            {
                this.LogVerbose("Connection from IP: {ip}", args.DeviceIpAddress);
                SendUrlToPanel();
            }
            else
            {
                this.LogVerbose("Disconnection from IP: {ip}", args.DeviceIpAddress);
            }
        }

        /// <summary>
        /// Gets the URL with the correct IP address based on the connected devices and the Crestron processor's IP address.
        /// </summary>
        /// <param name="url"></param>
        /// <returns></returns>
        private string GetUrlWithCorrectIp(string url)
        {
            var lanAdapterId = CrestronEthernetHelper.GetAdapterdIdForSpecifiedAdapterType(EthernetAdapterType.EthernetLANAdapter);

            var processorIp = CrestronEthernetHelper.GetEthernetParameter(CrestronEthernetHelper.ETHERNET_PARAMETER_TO_GET.GET_CURRENT_IP_ADDRESS, lanAdapterId);

            if (csIpAddress == null || csSubnetMask == null || url == null)
            {
                this.LogWarning("CS IP Address Subnet Mask or url is null, cannot determine correct IP for URL");
                return url;
            }

            this.LogVerbose("Processor IP: {processorIp}, CS IP: {csIpAddress}, CS Subnet Mask: {csSubnetMask}", processorIp, csIpAddress, csSubnetMask);
            this.LogVerbose("Connected IP Count: {connectedIps}", ConnectedIps.Count);

            var ip = ConnectedIps.Any(ipInfo =>
            {
                if (IPAddress.TryParse(ipInfo.DeviceIpAddress, out var parsedIp))
                {
                    return csIpAddress.IsInSameSubnet(parsedIp, csSubnetMask);
                }
                this.LogWarning("Invalid IP address: {deviceIpAddress}", ipInfo.DeviceIpAddress);
                return false;
            }) ? csIpAddress.ToString() : processorIp;

            var match = Regex.Match(url, @"^(https?)://([^:/]+):\d+/mc/app\?token=.+$");
            if (match.Success)
            {
                string ipa = match.Groups[2].Value;
                // ip will be "192.168.1.100"
            }

            // replace the host but preserve whatever scheme (http/https) is already present in the URL
            var updatedUrl = Regex.Replace(url, @"^(https?)://[^:/]+", $"$1://{ip}");

            this.LogVerbose("Updated URL: {updatedUrl}", updatedUrl);

            return updatedUrl;
        }

        /// <summary>
        /// Appends a unique cache busting query parameter to the URL so the panel's browser treats it as
        /// a new address and re-downloads the app instead of serving whatever it has cached.
        /// </summary>
        /// <param name="url">The URL to add the cache buster to</param>
        /// <returns>The URL with a freshly generated cache busting parameter</returns>
        private string GetUrlWithCacheBuster(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return url;
            }

            // drop any cache buster left over from a previous send so they don't accumulate.
            // the leading '?' or '&' is kept so the rest of the query string stays intact
            var cleanUrl = Regex.Replace(url, $@"([?&]){CacheBusterParamName}=[^&]*&?", "$1").TrimEnd('?', '&');

            var separator = cleanUrl.Contains("?") ? "&" : "?";

            var bustedUrl = $"{cleanUrl}{separator}{CacheBusterParamName}={Guid.NewGuid():N}";

            this.LogVerbose("URL with cache buster: {bustedUrl}", bustedUrl);

            return bustedUrl;
        }

        private void SubscribeForMobileControlUpdates()
        {
            foreach (var dev in DeviceManager.AllDevices)
            {
                Debug.LogMessage(Serilog.Events.LogEventLevel.Information, this, $"{dev.Key}:{dev.GetType().Name}");
            }

            var mcList = DeviceManager.AllDevices.OfType<MobileControlSystemController>().ToList();

            if (mcList.Count == 0)
            {
                this.LogError("No Mobile Control controller found");

                return;
            }

            // use first in list, since there should only be one.
            var mc = mcList[0];

            var bridge = mc.GetRoomBridge(_config.DefaultRoomKey);

            if (bridge == null)
            {
                this.LogInformation("No Mobile Control bridge for {roomKey} found", _config.DefaultRoomKey);
                return;
            }

            _bridge = bridge;

            _bridge.UserCodeChanged += UpdateFeedbacks;
            _bridge.AppUrlChanged += (s, a) =>
            {
                this.LogInformation("AppURL changed: {appURL}", _bridge.AppUrl);
                SetAppUrl(_bridge.AppUrl);
                UpdateCustomLogoUrls();
                UpdateFeedbacks(s, a);
            };

            SetAppUrl(_bridge.AppUrl);
            UpdateCustomLogoUrls();
        }

        /// <summary>
        /// Resolves the room's configured custom logos (light and dark background variants, if any) into
        /// absolute URLs served from this processor's own slot-specific logo folder, and updates
        /// CustomLogoUrlLightBkgndFeedback / CustomLogoUrlDarkBkgndFeedback accordingly.
        /// </summary>
        private void UpdateCustomLogoUrls()
        {
            var room = DeviceManager.AllDevices.OfType<IEssentialsRoom>()
                .FirstOrDefault(r => r.Key == _config.DefaultRoomKey);

            _customLogoUrlLightBkgnd = ResolveLogoUrl(room?.LogoUrlLightBkgnd);
            _customLogoUrlDarkBkgnd = ResolveLogoUrl(room?.LogoUrlDarkBkgnd);

            CustomLogoUrlLightBkgndFeedback.FireUpdate();
            CustomLogoUrlDarkBkgndFeedback.FireUpdate();
        }

        /// <summary>
        /// Resolves a room-configured logo file path into an absolute URL served from this processor's own
        /// slot-specific logo folder (e.g. http://{ip}:{port}/mc/app/logo/{filename}). Returns an empty
        /// string if <paramref name="customLogoPath"/> is null/empty, or the app URL can't be determined.
        /// </summary>
        private string ResolveLogoUrl(string customLogoPath)
        {
            if (string.IsNullOrEmpty(customLogoPath) || string.IsNullOrEmpty(_bridge?.AppUrl))
            {
                return string.Empty;
            }

            var originMatch = Regex.Match(_bridge.AppUrl, @"^(https?://[^/]+)");

            if (!originMatch.Success)
            {
                this.LogWarning("Could not determine origin from AppUrl '{appUrl}', cannot build custom logo URL", _bridge.AppUrl);
                return string.Empty;
            }

            // Path.GetFileName strips any directory components, matching the server's own image
            // request handler, which only ever resolves a bare filename within its logo folder.
            var filename = Path.GetFileName(customLogoPath);
            var logoUrl = $"{originMatch.Groups[1].Value}/mc/app/logo/{filename}";

            return GetUrlWithCorrectIp(logoUrl);
        }

        /// <summary>
        /// Sets the application URL and updates the corresponding feedback.
        /// </summary>
        /// <param name="url">The new application URL to set.</param>
        /// <summary>
        /// SetAppUrl method
        /// </summary>
        public void SetAppUrl(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                this.LogInformation("AppUrl is null or empty, skipping SetAppUrl");
                return;
            }

            _appUrl = GetUrlWithCacheBuster(ResolveAppUrlHost(url));

            AppUrlFeedback.FireUpdate();
        }

        /// <summary>
        /// Points the URL at the configured development server if there is one, otherwise at the
        /// processor IP the panel can reach.
        /// </summary>
        private string ResolveAppUrlHost(string url)
        {
            if (localConfig.DevelopmentServerAddress == null)
            {
                return GetUrlWithCorrectIp(url);
            }

            var devServerAddress = localConfig.DevelopmentServerAddress.TrimEnd('/');
            url = Regex.Replace(url, @"^(https?)://[^/]+", $"$1://{devServerAddress}");
            // Dev servers (e.g. Vite with base "/mc/app/") only match the app path with its
            // trailing slash; the processor's own server accepts "/mc/app?token=..." without it.
            url = Regex.Replace(url, @"/mc/app(?=\?|$)", "/mc/app/");

            this.LogInformation("Using development server address, updated URL: {url}", url);

            return url;
        }

        private void UpdateFeedbacks(object sender, EventArgs args)
        {
            UpdateFeedbacks();
        }

        private void UpdateFeedbacks()
        {
            foreach (var feedback in Feedbacks) { this.LogDebug("Updating {feedbackKey}", feedback.Key); feedback.FireUpdate(); }
        }

        private void UpdateZoomFeedbacks()
        {
            foreach (var feedback in ZoomFeedbacks)
            {
                this.LogDebug("Updating {feedbackKey}", feedback.Key);
                feedback.FireUpdate();
            }
        }

        /// <summary>
        /// HideOpenApp method
        /// </summary>
        public virtual void HideOpenApp()
        {
            var appControl = AppControl;

            if (appControl != null)
            {
                appControl.HideOpenedApplication();
                return;
            }

            if (Panel is TswX60BaseClass x60Panel)
            {
                x60Panel.ExtenderApplicationControlReservedSigs.HideOpenApplication();
                return;
            }
        }

        /// <summary>
        /// OpenApp method
        /// </summary>
        public virtual void OpenApp()
        {
            var appControl = AppControl;

            if (appControl != null)
            {
                appControl.OpenApplication();
                return;
            }

            if (Panel is TswX60WithZoomRoomAppReservedSigs)
            {
                this.LogInformation("X60 panel does not support zoom app");
                return;
            }
        }

        /// <summary>
        /// CloseOpenApp method
        /// </summary>
        public virtual void CloseOpenApp()
        {
            var appControl = AppControl;

            if (appControl != null)
            {
                appControl.CloseOpenedApplication();
                return;
            }

            if (Panel is TswX60WithZoomRoomAppReservedSigs x60Panel)
            {
                x60Panel.ExtenderApplicationControlReservedSigs.CloseOpenedApplication();
                return;
            }
        }

        /// <summary>
        /// EndZoomCall method
        /// </summary>
        public void EndZoomCall()
        {
            if (Panel is TsxBase)
            {
                this.LogInformation("Ending a Zoom call isn't supported on this panel");
                return;
            }

            if (Panel is TswXX70Base x70Panel)
            {
                x70Panel.ExtenderZoomRoomAppReservedSigs.ZoomRoomEndCall();
                return;
            }

            if (Panel is TswX60WithZoomRoomAppReservedSigs x60Panel)
            {
                x60Panel.ExtenderZoomRoomAppReservedSigs.ZoomRoomEndCall();
                return;
            }
        }

        /// <summary>
        /// UpdateDeviceInfo method
        /// </summary>
        public void UpdateDeviceInfo()
        {
            if (Panel is TswXX70Base x70Panel)
            {
                DeviceInfo.MacAddress = x70Panel.ExtenderEthernetReservedSigs.MacAddressFeedback.StringValue;
                DeviceInfo.IpAddress = x70Panel.ExtenderEthernetReservedSigs.IpAddressFeedback.StringValue;

                var handler = DeviceInfoChanged;

                if (handler == null)
                {
                    return;
                }

                handler(this, new DeviceInfoEventArgs(DeviceInfo));
            }

            if (Panel is TswX60WithZoomRoomAppReservedSigs x60Panel)
            {
                DeviceInfo.MacAddress = x60Panel.ExtenderEthernetReservedSigs.MacAddressFeedback.StringValue;
                DeviceInfo.IpAddress = x60Panel.ExtenderEthernetReservedSigs.IpAddressFeedback.StringValue;

                var handler = DeviceInfoChanged;

                if (handler == null)
                {
                    return;
                }

                handler(this, new DeviceInfoEventArgs(DeviceInfo));
            }

            this.LogDebug("MAC: {macAddress} IP: {ipAddress}", DeviceInfo.MacAddress, DeviceInfo.IpAddress);
        }

        /// <summary>
        /// Force a reload of the iframe on the panel connected to this IP ID
        /// </summary>
        public void ReloadIframe()
        {
            this.LogInformation("Pulsing join 1");
            Panel.PulseBool(1, 100);
        }
    }

    /// <summary>
    /// Represents a MobileControlTouchpanelControllerFactory
    /// </summary>
    public class MobileControlTouchpanelControllerFactory : EssentialsPluginDeviceFactory<MobileControlTouchpanelController>
    {
        private Dictionary<string, Func<uint, CrestronControlSystem, string, BasicTriListWithSmartObject>> factories;

        /// <summary>
        /// Initializes a new instance of the MobileControlTouchpanelControllerFactory class.
        /// Sets up supported device type names and minimum framework version requirements.
        /// </summary>
        public MobileControlTouchpanelControllerFactory()
        {
            TypeNames = new List<string>() { "mccrestronapp", "mctsw550", "mctsw750", "mctsw1050", "mctsw560", "mctsw760", "mctsw1060", "mctsw570", "mctsw770", "mcts770", "mctsw770gv", "mcts770gv", "mctsw1070", "mcts1070", "mctsw1070gv", "mcts1070gv", "mctsw1080", "mcts1080", "mctsw1080gv", "mcts1080gv", "mcxpanel", "mcdge1000", "mcucengineflexteams" };
            MinimumEssentialsFrameworkVersion = "2.0.0";

            factories = new Dictionary<string, Func<uint, CrestronControlSystem, string, BasicTriListWithSmartObject>>
            {
                {"crestronapp", (id, controlSystem, projectName) => {
                    var app = new CrestronApp(id, Global.ControlSystem);
                    app.ParameterProjectName.Value = projectName;
                    return app;
                }},
                {"xpanel", (id, controlSystem, projectName) => new XpanelForHtml5(id, controlSystem)},
                {"tsw550", (id, controlSystem, projectName) => new Tsw550(id, controlSystem)},
                {"tsw552", (id, controlSystem, projectName) => new Tsw552(id, controlSystem)},
                {"tsw560", (id, controlSystem, projectName) => new Tsw560(id, controlSystem)},
                {"tsw750", (id, controlSystem, projectName) => new Tsw750(id, controlSystem)},
                {"tsw752", (id, controlSystem, projectName) => new Tsw752(id, controlSystem)},
                {"tsw760", (id, controlSystem, projectName) => new Tsw760(id, controlSystem)},
                {"tsw1050", (id, controlSystem, projectName) => new Tsw1050(id, controlSystem)},
                {"tsw1052", (id, controlSystem, projectName) => new Tsw1052(id, controlSystem)},
                {"tsw1060", (id, controlSystem, projectName) => new Tsw1060(id, controlSystem)},
                {"tsw570", (id, controlSystem, projectName) => new Tsw570(id, controlSystem)},
                {"tsw770", (id, controlSystem, projectName) => new Tsw770(id, controlSystem)},
                {"tsw770gv", (id, controlSystem, projectName) => new Tsw770GV(id, controlSystem)},
                {"ts770", (id, controlSystem, projectName) => new Ts770(id, controlSystem)},
                {"ts770gv", (id, controlSystem, projectName) => new Ts770GV(id, controlSystem)},
                {"tsw1070", (id, controlSystem, projectName) => new Tsw1070(id, controlSystem)},
                {"tsw1070gv", (id, controlSystem, projectName) => new Tsw1070GV(id, controlSystem)},
                {"ts1070", (id, controlSystem, projectName) => new Ts1070(id, controlSystem)},
                {"ts1070gv", (id, controlSystem, projectName) => new Ts1070GV(id, controlSystem)},
                {"tsw1080", (id, controlSystem, projectName) => new Tsw1080(id, controlSystem)},
                {"tsw1080gv", (id, controlSystem, projectName) => new Tsw1080GV(id, controlSystem)},
                {"ts1080", (id, controlSystem, projectName) => new Ts1080(id, controlSystem)},
                {"ts1080gv", (id, controlSystem, projectName) => new Ts1080GV(id, controlSystem)},
                {"dge1000", (id, controlSystem, projectName) => new Dge1000(id, controlSystem)},
                {"ucengineflexteams", (id, controlSystem, projectName) => new UcEngineFlexTeams(id, controlSystem)}
            };
        }

        /// <summary>
        /// Builds a MobileControlTouchpanelController device from the provided device configuration.
        /// </summary>
        /// <param name="dc">The device configuration containing the device properties and settings.</param>
        /// <returns>A configured MobileControlTouchpanelController instance.</returns>
        /// <summary>
        /// BuildDevice method
        /// </summary>
        public override EssentialsDevice BuildDevice(DeviceConfig dc)
        {
            var comm = CommFactory.GetControlPropertiesConfig(dc);
            var props = JsonConvert.DeserializeObject<MobileControlTouchpanelProperties>(dc.Properties.ToString());

            var panel = GetPanelForType(dc.Type, comm.IpIdInt, props.ProjectName);

            if (panel == null)
            {
                Debug.LogError("Unable to create Touchpanel for type {type}. Touchpanel Controller WILL NOT function correctly", dc.Type);
            }

            if (panel is UcEngineFlexTeams engine)
            {
                Debug.LogDebug("Factory Attempting to create new MobileControlUcEngineController");

                return new MobileControlUcEngineController(dc.Key, dc.Name, engine, props);
            }

            Debug.LogDebug("Factory Attempting to create new MobileControlTouchpanelController");

            var panelController = new MobileControlTouchpanelController(dc.Key, dc.Name, panel, props);

            return panelController;
        }

        private BasicTriListWithSmartObject GetPanelForType(string type, uint id, string projectName)
        {
            type = type.ToLower().Replace("mc", "");

            try
            {
                if (!factories.TryGetValue(type, out var buildCrestronHardwareDevice))
                {
                    Debug.LogError("Cannot create TSW controller with type {type}", type);
                    return null;
                }

                return buildCrestronHardwareDevice(id, Global.ControlSystem, projectName);
            }
            catch (Exception e)
            {
                Debug.LogError("Cannot create TSW base class. Panel will not function: {message}", e.Message);
                Debug.LogDebug(e, "Stack Trace: ");
                return null;
            }
        }
    }
}