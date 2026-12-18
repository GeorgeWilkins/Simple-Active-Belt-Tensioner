using GameReaderCommon;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Series;
using SimHub;
using SimHub.Plugins;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WoteverCommon.RawInput.Win32;
using WoteverLocalization;


namespace User.ActiveBeltTensioner
{
    [PluginDescription("A control panel for the 'Simple Active Belt Tensioner'")]
    [PluginAuthor("George Wilkins")]
    [PluginName("Simple Active Belt Tensioner")]
    public class DevicePlugin : IPlugin, IDataPlugin, IWPFSettingsV2, IReusable, INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        protected void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        public DeviceSettings Settings;

        public PluginManager PluginManager { get; set; }

        public ImageSource PictureIcon => new BitmapImage(new Uri("pack://application:,,,/User.ActiveBeltTensioner;component/Graphics/MenuIcon.png", UriKind.Absolute));

        public string LeftMenuTitle => SLoc.GetValue("SABT_Plugin");

        public MotorController MotorController;

        public int SelectedTabIndex { get; set; } = 0;

        private static string _settingsName = "SimpleActiveBeltTensioner";
        private static readonly HttpClient _updateClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        private static int _updateCheckStarted;
        private CancellationTokenSource _lifetimeCancellation;
        private CancellationTokenSource _updateCancellation;

        private readonly object _motorControllerLock = new object();
        private readonly object _telemetryLock = new object();
        private TelemetrySnapshot _latestTelemetry;

        private PhysicsForceCalculator _physicsCalculator;
        private Stopwatch _controlLoopStopwatch;

        private readonly AutoResetEvent _hasTelemetryArrived = new AutoResetEvent(false);
        private const int _controlLoopInterval = 3; // Milliseconds;
        private const int _automaticTuningUpdateInterval = 16; // Milliseconds (~60FPS)
        private Thread _controlThread;
        private volatile bool _runControlLoop = false;

        private volatile bool _isEnabled = false;
        private volatile bool _hasBeenInactive = true;
        private volatile bool _hasBypassedActivationWarning = false;

        public bool IsEnabled
        {
            get { return _isEnabled; }
            set
            {
                if (_isEnabled != value)
                {
                    _isEnabled = value;
                    OnPropertyChanged(nameof(IsEnabled));

                    if (_isEnabled)
                    {
                        DoWithoutWaiting(devicePlugin =>
                        {
                            devicePlugin.MotorController?.Connect();
                        });
                    }
                    else
                    {
                        DoWithoutWaiting(devicePlugin =>
                        {
                            devicePlugin.MotorController?.Stop();
                        });

                        _hasBeenInactive = true;
                    }
                }
            }
        }

        private string _currentGame = string.Empty;
        public string CurrentGame
        {
            get { return _currentGame; }
            set
            {
                string newValue = value ?? string.Empty;
                if (_currentGame != newValue)
                {
                    _currentGame = newValue;
                    OnPropertyChanged(nameof(CurrentGame));

                    if (Settings != null && Settings.IsAutomaticallySwitching)
                    {
                        Settings.ChangeActiveProfile();
                    }
                }
            }
        }

        private string _currentVehicle = string.Empty;
        public string CurrentVehicle
        {
            get { return _currentVehicle; }
            set
            {
                string newValue = value ?? string.Empty;
                if (_currentVehicle != newValue)
                {
                    _currentVehicle = newValue;
                    OnPropertyChanged(nameof(CurrentVehicle));
                    OnPropertyChanged(nameof(HasCurrentVehicle));

                    if (Settings != null && Settings.IsAutomaticallySwitching)
                    {
                        Settings.ChangeActiveProfile();
                    }
                }
            }
        }

        public bool HasCurrentVehicle
        {
            get { return _currentVehicle != string.Empty; }
        }

        private bool _isAutomaticallyTuning = false;
        public bool IsAutomaticallyTuning
        {
            get { return _isAutomaticallyTuning; }
            set
            {
                if (_isAutomaticallyTuning != value)
                {
                    _isAutomaticallyTuning = value;
                    OnPropertyChanged(nameof(IsAutomaticallyTuning));
                    OnPropertyChanged(nameof(IsNotAutomaticallyTuning));

                    if (_isAutomaticallyTuning)
                    {
                        Settings.IsAutomaticallySwitching = false;

                        if (!_latestTelemetry.IsActive)
                        {
                            ForegroundPrompt.ShowDialog(
                                SLoc.GetValue("SABT_Message_AutomaticTuningRequiresTelemetry"),
                                "Prompt.Telemetry.png",
                                false
                            );

                            IsAutomaticallyTuning = false;

                            return;
                        }

                        bool shouldProceed = false;

                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            shouldProceed = ForegroundPrompt.ShowDialog(
                                SLoc.GetValue("SABT_Message_AutomaticTuningReset"),
                                "Prompt.Telemetry.png",
                                true
                            );
                        });

                        if (shouldProceed)
                        {
                            Settings.MinimumSurge = -1;
                            Settings.MaximumSurge = 1;
                            Settings.MinimumSway = -1;
                            Settings.MaximumSway = 1;
                            Settings.MinimumHeave = -20;
                            Settings.MaximumHeave = 40;

                            Settings.ShoulderSurgeGain = 100;
                            Settings.ShoulderSwayGain = 100;
                            Settings.ShoulderHeaveGain = 100;

                            IsEnabled = false;
                        }
                        else
                        {
                            IsAutomaticallyTuning = false;
                        }
                    }
                }
            }
        }
        public bool IsNotAutomaticallyTuning
        {
            get { return !_isAutomaticallyTuning; }
        }

        public System.Windows.Controls.Control GetWPFSettingsControl(PluginManager pluginManager)
        {
            return new DeviceControl(this);
        }

        /// <summary>Called by SimHub to initialise the plugin</summary>
        public void Init(PluginManager pluginManager)
        {
            Logging.Current.Info("SABT: Initialising...");

            // Obtain Game & Vehicle
            CurrentGame = (
                pluginManager.GetPropertyValue("DataCorePlugin.CurrentGame")?.ToString() ??
                string.Empty
            );
            CurrentVehicle = (
                pluginManager.GetPropertyValue("DataCorePlugin.NewData.CarClass")?.ToString() ??
                pluginManager.GetPropertyValue("DataCorePlugin.NewData.CarModel")?.ToString() ??
                string.Empty
            );

            // Load Serialised Settings
            Settings = LoadSettings();
            _lifetimeCancellation = new CancellationTokenSource();
            _updateCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);

            // Register Actions (For External Control)
            pluginManager.AddAction(
                actionName: "SABT.ToggleEffects",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Toggling effects from external input");

                        devicePlugin._hasBypassedActivationWarning = false;
                        devicePlugin.IsEnabled = !devicePlugin.IsEnabled;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.ToggleEffectsWithoutWarning",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Toggling effects from external input (without warning)");

                        devicePlugin._hasBypassedActivationWarning = devicePlugin.IsEnabled ? false : true;
                        devicePlugin.IsEnabled = !devicePlugin.IsEnabled;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.TurnEffectsOn",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Turning on effects from external input");

                        devicePlugin._hasBypassedActivationWarning = false;
                        devicePlugin.IsEnabled = true;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.TurnEffectsOnWithoutWarning",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Turning on effects from external input (without warning)");

                        devicePlugin._hasBypassedActivationWarning = devicePlugin.IsEnabled ? false : true;
                        devicePlugin.IsEnabled = true;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.TurnEffectsOff",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Turning off effects from external input");

                        devicePlugin._hasBypassedActivationWarning = false;
                        devicePlugin.IsEnabled = false;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.IncreaseIdleTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Increasing idle tension from external input");

                        devicePlugin.Settings.IdleTension += devicePlugin.Settings.ControlStep;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.DecreaseIdleTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Decreasing idle tension from external input");

                        devicePlugin.Settings.IdleTension -= devicePlugin.Settings.ControlStep;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.IncreaseRestingTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Increasing resting tension from external input");

                        devicePlugin.Settings.RestingTension += devicePlugin.Settings.ControlStep;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.DecreaseRestingTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Decreasing resting tension from external input");

                        devicePlugin.Settings.RestingTension -= devicePlugin.Settings.ControlStep;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.IncreaseMaximumTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Increasing maximum tension from external input");
                        devicePlugin.Settings.MaximumTension += devicePlugin.Settings.ControlStep;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.DecreaseMaximumTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Decreasing maximum tension from external input");

                        devicePlugin.Settings.MaximumTension -= devicePlugin.Settings.ControlStep;
                    });
                }
            );

            // Expose Properties
            pluginManager.AttachDelegate("SABT.IsEnabled", typeof(DevicePlugin), () => IsEnabled);
            pluginManager.AttachDelegate("SABT.IdleTension", typeof(DevicePlugin), () => Settings.IdleTension);
            pluginManager.AttachDelegate("SABT.RestingTension", typeof(DevicePlugin), () => Settings.RestingTension);
            pluginManager.AttachDelegate("SABT.MaximumTension", typeof(DevicePlugin), () => Settings.MaximumTension);
            pluginManager.AttachDelegate("SABT.MotorTemperature1", typeof(DevicePlugin), () => MotorController.Motors[0].Temperature);
            pluginManager.AttachDelegate("SABT.MotorTemperature2", typeof(DevicePlugin), () => MotorController.Motors[1].Temperature);
            pluginManager.AttachDelegate("SABT.MotorTemperature3", typeof(DevicePlugin), () => MotorController.Motors[2].Temperature);
            pluginManager.AttachDelegate("SABT.MotorTemperature4", typeof(DevicePlugin), () => MotorController.Motors[3].Temperature);
            pluginManager.AttachDelegate("SABT.MotorTorque1", typeof(DevicePlugin), () => MotorController.Motors[0].Torque);
            pluginManager.AttachDelegate("SABT.MotorTorque2", typeof(DevicePlugin), () => MotorController.Motors[1].Torque);
            pluginManager.AttachDelegate("SABT.MotorTorque3", typeof(DevicePlugin), () => MotorController.Motors[2].Torque);
            pluginManager.AttachDelegate("SABT.MotorTorque4", typeof(DevicePlugin), () => MotorController.Motors[3].Torque);

            // Initialise Motor Controller
            MotorController = new MotorController(this);

            DoWithoutWaiting(devicePlugin =>
            {
                devicePlugin.MotorController.LoadMotorConfigurations();
                devicePlugin.MotorController.DetectDevices();
                devicePlugin.MotorController.DetectMotors();
            });

            // Initialise Physics Calculator
            _physicsCalculator = new PhysicsForceCalculator(Settings);

            // Initialise Telemetry Graph
            InitialiseTelemetryGraph();
            UpdateTelemetryGraphThresholds(Settings);
            UpdateTelemetryGraph(new TelemetrySnapshot(), 0, 0, 0, 0);

            // Start Control Loop
            _runControlLoop = true;
            _controlThread = new Thread(ControlLoop)
            {
                IsBackground = true,
                Name = "SABT.ControlLoop"
            };
            _controlThread.Start();

            if (Interlocked.Exchange(ref _updateCheckStarted, 1) == 0)
            {
                CheckForUpdates(true);
            }
        }

        /// <summary>Makes a web request to obtain the latest version of the plugin, then prompts for isAutomatic installation of the update if available</summary>
        public async void CheckForUpdates(bool isAutomatic = false)
        {
            if (isAutomatic && (Settings == null || !Settings.IsAutomaticallyUpdating))
            {
                return;
            }

            CancellationToken cancellationToken = isAutomatic ? _updateCancellation.Token : _lifetimeCancellation.Token;
            try
            {
                string currentVersion = typeof(DevicePlugin)
                    .Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                    ?.InformationalVersion;

                if (string.IsNullOrWhiteSpace(currentVersion))
                {
                    currentVersion = typeof(DevicePlugin).Assembly.GetName().Version.ToString(3);
                }

                string requestUrl = "https://sabt.georgewilkins.co.uk/version?current=v" + Uri.EscapeDataString(currentVersion);

                Logging.Current.Info("SABT: Checking Plugin Version (" + currentVersion + ")");

                string responseBody;
                using (HttpResponseMessage responseMessage = await _updateClient.GetAsync(requestUrl, cancellationToken))
                {
                    responseMessage.EnsureSuccessStatusCode();
                    responseBody = await responseMessage.Content.ReadAsStringAsync();
                }
                JObject response = JObject.Parse(responseBody);
                JToken shouldUpdateToken = response["shouldUpdate"];
                JToken targetVersionToken = response["target"];

                if (cancellationToken.IsCancellationRequested || (isAutomatic && !Settings.IsAutomaticallyUpdating))
                {
                    return;
                }

                if (shouldUpdateToken?.Type != JTokenType.Boolean || targetVersionToken?.Type != JTokenType.String)
                {
                    throw new JsonException("Invalid update check response");
                }

                string targetVersion = targetVersionToken.Value<string>();
                bool shouldUpdate = shouldUpdateToken.Value<bool>();

                Logging.Current.Info("SABT: Found Target Plugin Version (" + targetVersion + ", " + (shouldUpdate ? "Update Required" : "Update Not Required") + ")");

                if (!shouldUpdate)
                {
                    if (!isAutomatic)
                    {
                        ForegroundPrompt.ShowDialog(
                            SLoc.GetValue("SABT_Message_UpdateNotAvailable"),
                            "Prompt.Settings.png",
                            false
                        );
                    }
                    return;
                }

                if (!Regex.IsMatch(targetVersion ?? string.Empty, @"^v[0-9]+\.[0-9]+\.[0-9]+$", RegexOptions.CultureInvariant))
                {
                    throw new JsonException("Invalid target version in update check response");
                }

                Logging.Current.Info("SABT: Identified New Target Plugin Version (" + currentVersion + " > " + targetVersion + ")");

                if (
                    !ForegroundPrompt.ShowDialog(
                        string.Format(
                            CultureInfo.CurrentCulture,
                            SLoc.GetValue("SABT_Message_UpdateAvailable"),
                            targetVersion
                        ),
                        "Prompt.Settings.png",
                        true
                    )
                )
                {
                    Logging.Current.Warn("SABT: Plugin Update Refused");

                    return;
                }

                string releaseUrl = "https://raw.githubusercontent.com/GeorgeWilkins/Simple-Active-Belt-Tensioner/refs/tags/" + targetVersion + "/Software/SABT%20SimHub%20Plugin.zip";

                try
                {
                    Application application = Application.Current;
                    if (application != null && !application.Dispatcher.HasShutdownStarted)
                    {
                        await UpdateInstaller.PrepareAndLaunch(releaseUrl, cancellationToken);
                        await application.Dispatcher.InvokeAsync(() => application.Shutdown());
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Logging.Current.Info("SABT: Plugin Update Cancelled");
                }
                catch (Exception)
                {
                    Logging.Current.Error("SABT: Plugin Update Preparation Failed");

                    ForegroundPrompt.ShowDialog(
                        SLoc.GetValue("SABT_Message_UpdateFailed"),
                        "Prompt.Settings.png",
                        false
                    );
                }
            }
            catch (HttpRequestException)
            {
                Logging.Current.Warn("SABT: Plugin Version Check Request Failed");
            }
            catch (TaskCanceledException)
            {
                Logging.Current.Warn("SABT: Plugin Version Check Aborted");
            }
            catch (JsonException)
            {
                Logging.Current.Warn("SABT: Plugin Version Check Retrieved Invalid JSON");
            }
        }

        private DeviceSettings ConfigureSettings(DeviceSettings settings)
        {
            DeviceSettings configuredSettings = settings ?? new DeviceSettings();

            configuredSettings.Initialise(this);

            configuredSettings.Persist = () =>
            {
                Logging.Current.Info("SABT: Persisting settings...");

                this.SaveCommonSettings(_settingsName, configuredSettings);
            };
            configuredSettings.PropertyChanged += OnSettingsChanged;

            return configuredSettings;
        }

        private DeviceSettings LoadSettings()
        {
            Logging.Current.Info("SABT: Loading settings...");

            DeviceSettings settings = this.ReadCommonSettings<DeviceSettings>(_settingsName, () => new DeviceSettings()) ?? new DeviceSettings();

            return ConfigureSettings(settings);
        }

        public void ResetSettings()
        {
            if (
                ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_ResetWarning"),
                    "Prompt.Settings.png",
                    true
                )
            )
            {
                Logging.Current.Info("SABT: Resetting plugin settings to defaults...");

                IsEnabled = false;
                IsAutomaticallyTuning = false;

                if (Settings != null)
                {
                    Settings.PropertyChanged -= OnSettingsChanged;
                }

                Settings = ConfigureSettings(new DeviceSettings());
                Settings.Persist?.Invoke();

                _physicsCalculator = new PhysicsForceCalculator(Settings);

                UpdateTelemetryGraphThresholds(Settings);
                UpdateTelemetryGraphFilters();

                DoWithoutWaiting(devicePlugin =>
                {
                    devicePlugin.Settings.MotorConfigurations.Clear();

                    devicePlugin.MotorController.ClearMotorConfigurations();
                    devicePlugin.MotorController.SaveMotorConfigurations();
                    devicePlugin.MotorController.DetectDevices();
                    devicePlugin.MotorController.DetectMotors();
                });

                Logging.Current.Info("SABT: Settings reset complete");
            }
        }

        /// <summary>Selectively initiates side effects for settings property changes</summary>
        private void OnSettingsChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Settings.IsAutomaticallyUpdating) && !Settings.IsAutomaticallyUpdating)
            {
                _updateCancellation?.Cancel();
                return;
            }

            if (
                e.PropertyName == nameof(Settings.DeviceIdentifier)
            )
            {
                IsEnabled = false;

                return;
            }

            if (
                e.PropertyName == nameof(Settings.UpshiftingModifiers) ||
                e.PropertyName == nameof(Settings.LeftWaistBias) ||
                e.PropertyName == nameof(Settings.RightWaistBias) ||
                e.PropertyName == nameof(Settings.LeftShoulderBias) ||
                e.PropertyName == nameof(Settings.RightShoulderBias) ||
                e.PropertyName == nameof(Settings.WaistSurgeGain) ||
                e.PropertyName == nameof(Settings.WaistSwayGain) ||
                e.PropertyName == nameof(Settings.WaistHeaveGain) ||
                e.PropertyName == nameof(Settings.ShoulderSurgeGain) ||
                e.PropertyName == nameof(Settings.ShoulderSwayGain) ||
                e.PropertyName == nameof(Settings.ShoulderHeaveGain) ||
                e.PropertyName == nameof(Settings.EngineStrength) ||
                e.PropertyName == nameof(Settings.UpshiftingStrength)
            )
            {
                _physicsCalculator?.ApplySettings(Settings);

                return;
            }

            if (
                e.PropertyName == nameof(Settings.MinimumSurge) ||
                e.PropertyName == nameof(Settings.MaximumSurge) ||
                e.PropertyName == nameof(Settings.MinimumSway) ||
                e.PropertyName == nameof(Settings.MaximumSway) ||
                e.PropertyName == nameof(Settings.MinimumHeave) ||
                e.PropertyName == nameof(Settings.MaximumHeave)
            )
            {
                UpdateTelemetryGraphThresholds(Settings);

                return;
            }

            if (
                e.PropertyName == nameof(Settings.ShowSurgePlot) ||
                e.PropertyName == nameof(Settings.ShowSwayPlot) ||
                e.PropertyName == nameof(Settings.ShowHeavePlot) ||
                e.PropertyName == nameof(Settings.ShowTorquePlot)
            )
            {
                UpdateTelemetryGraphFilters();

                return;
            }

            if (
                e.PropertyName == nameof(Settings.SeatDegreesFromVertical) ||
                e.PropertyName == nameof(Settings.WaistBeltDegreesFromVertical)
            )
            {
                _physicsCalculator = new PhysicsForceCalculator(Settings);

                return;
            }

            if (
                e.PropertyName == nameof(Settings.ActiveProfileKey)
            )
            {
                IsAutomaticallyTuning = false;
            }
        }

        /// <summary>Called by SimHub when new telemetry data is available</summary>
        public void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            TelemetrySnapshot telemetrySnapshot = TelemetrySnapshot.Create(data);

            lock (_telemetryLock)
            {
                _latestTelemetry = telemetrySnapshot;
            }

            CurrentGame = data.GameName ?? String.Empty;
            CurrentVehicle = data.NewData?.CarClass ?? data.NewData?.CarModel ?? String.Empty;

            _hasTelemetryArrived.Set();
        }

        /// <summary>Called by SimHub when the plugin is unloaded, allowing the graceful release of connections and resources</summary>
        public void End(PluginManager pluginManager)
        {
            Logging.Current.Info($"SABT: Ending...");
            _lifetimeCancellation?.Cancel();

            if (pluginManager.IsApplicationExiting)
            {
                IsEnabled = false;
            }

            MotorController.SaveMotorConfigurations();

            this.SaveCommonSettings(_settingsName, Settings);

            _runControlLoop = false;
            _hasTelemetryArrived.Set();

            if (_controlThread != null)
            {
                _controlThread.Join(500);
                _controlThread = null;
            }

            MotorController.Disconnect(pluginManager.IsApplicationExiting);
        }

        public void FinalizePlugin()
        {
            Logging.Current.Info("SABT: Finalizing plugin...");
        }

        /// <summary>Evaluates the <see cref="TelemetrySnapshot"/> properties, then performs auto-tuning and calculates the appropriate effects to apply (sending commands to the motors if enabled)</summary>
        /// <remarks>Runs as a separate thread to keep effects processing and motor commands out of the <see cref="DataUpdate"/> calls</remarks>
        private void ControlLoop()
        {
            // Initialise Telemetry Buffers (For Auto-Tuning)
            const int telemetryBufferSize = 20;
            double[] telemetrySurgeBuffer = new double[telemetryBufferSize];
            double[] telemetrySwayBuffer = new double[telemetryBufferSize];
            double[] telemetryHeaveBuffer = new double[telemetryBufferSize];
            int telemetryBufferIndex = 0;

            // Monitor Control Loop Interval
            _controlLoopStopwatch = Stopwatch.StartNew();
            long latestPhysicsCalculationTime = 0;
            long latestAutomaticTuningUpdate = 0;

            while (_runControlLoop)
            {
                if (!_runControlLoop)
                {
                    break;
                }

                _hasTelemetryArrived.WaitOne(_controlLoopInterval); // Time-out Aggressively (For >60Hz Effects)

                TelemetrySnapshot telemetrySnapshot;
                lock (_telemetryLock)
                {
                    telemetrySnapshot = _latestTelemetry;
                }

                try
                {
                    // Send Telemetry To Physics Calculator
                    _physicsCalculator.CalculateForcesAndTorques(
                        telemetrySnapshot,
                        _controlLoopStopwatch.ElapsedMilliseconds - latestPhysicsCalculationTime,
                        out double leftShoulderTarget,
                        out double rightShoulderTarget,
                        out double leftWaistTarget,
                        out double rightWaistTarget
                    );

                    latestPhysicsCalculationTime = _controlLoopStopwatch.ElapsedMilliseconds;

                    // Check Game State & Tab Focus
                    if (telemetrySnapshot.IsActive && SelectedTabIndex == 2)
                    {
                        UpdateTelemetryGraph(
                            telemetrySnapshot,
                            leftWaistTarget,
                            rightWaistTarget,
                            leftShoulderTarget,
                            rightShoulderTarget
                        );
                    }
                    else
                    {
                        IsAutomaticallyTuning = false;
                    }

                    // Apply Automatic Tuning
                    if (IsAutomaticallyTuning)
                    {
                        int averagedSurge = GetAveragedTelemetryValue(telemetrySurgeBuffer, telemetrySnapshot.Surge, telemetryBufferIndex);
                        int averagedSway = GetAveragedTelemetryValue(telemetrySwayBuffer, Math.Abs(telemetrySnapshot.Sway), telemetryBufferIndex);
                        int averagedHeave = GetAveragedTelemetryValue(telemetryHeaveBuffer, telemetrySnapshot.Heave, telemetryBufferIndex);
                        
                        telemetryBufferIndex = (telemetryBufferIndex + 1) % telemetryBufferSize;

                        if ((_controlLoopStopwatch.ElapsedMilliseconds - latestAutomaticTuningUpdate) >= _automaticTuningUpdateInterval)
                        {
                            Settings.MaximumSurge = Math.Max(Settings.MaximumSurge, averagedSurge);
                            Settings.MinimumSurge = Math.Min(Settings.MinimumSurge, averagedSurge);
                            Settings.MaximumSway = Math.Max(Settings.MaximumSway, averagedSway);
                            Settings.MinimumSway = Settings.MaximumSway * -1;
                            Settings.MaximumHeave = Math.Max(Settings.MaximumHeave, averagedHeave);
                            Settings.MinimumHeave = Math.Min(Settings.MinimumHeave, averagedHeave);

                            latestAutomaticTuningUpdate = _controlLoopStopwatch.ElapsedMilliseconds;
                        }
                        
                        continue;
                    }

                    // Check State
                    if (!IsEnabled)
                    {
                        _hasBeenInactive = true;

                        continue;
                    }

                    MotorController motorController;
                    lock (_motorControllerLock)
                    {
                        motorController = MotorController;
                    }

                    if (_hasBeenInactive)
                    {
                        if (!motorController.HasDevice)
                        {
                            ForegroundPrompt.ShowDialog(
                                SLoc.GetValue("SABT_Message_NoDeviceDetected"),
                                "Prompt.Controller.Configuration.png",
                                false
                            );

                            IsEnabled = false;

                            continue;
                        }

                        if (!_hasBypassedActivationWarning)
                        {
                            bool shouldProceed = false;

                            Application.Current.Dispatcher.Invoke(() =>
                            {
                                shouldProceed = ForegroundPrompt.ShowDialog(
                                    SLoc.GetValue("SABT_Message_ActivationWarning"),
                                    "Prompt.Pulley.png",
                                    true
                                );
                            });

                            if (!shouldProceed)
                            {
                                IsEnabled = false;

                                continue;
                            }

                            motorController.Connect();

                            if (!motorController.HasAnyMappings)
                            {
                                ForegroundPrompt.ShowDialog(
                                    SLoc.GetValue("SABT_Message_NoMappedMotors"),
                                    "Prompt.Pulley.png",
                                    false
                                );
                            }
                        }

                        _hasBeenInactive = false;
                    }

                    _hasBypassedActivationWarning = false;

                    // Send To Motors
                    if (!motorController.IsBusy && motorController.HasDevice)
                    {
                        motorController.SetTorques(
                            leftShoulderTarget,
                            rightShoulderTarget,
                            leftWaistTarget,
                            rightWaistTarget
                        );
                    }
                }
                catch (Exception exception)
                {
                    Logging.Current.Error("SABT: " + exception.Message + "\nStack: " + exception.StackTrace);
                }
            }
        }

        /// <summary>An action wrapper for executing logic asynchronously</summary>
        public async Task DoWithoutWaiting(Action<DevicePlugin> actionToPerform)
        {
            string actionName = actionToPerform?.Method?.Name ?? "UnknownAction";

            try
            {
                await Task.Run(() => actionToPerform(this));
            }
            catch (Exception exception)
            {
                Logging.Current.Error($"SABT: Asynchronous process failed: {actionName} ({exception.Message})\nStack: {exception.StackTrace}");

                throw;
            }
        }

        /// <summary>An action wrapper for executing logic on the main thread (where triggering logic may not be)</summary>
        private void DoOnMainThread(Action<DevicePlugin> actionToPerform)
        {
            Dispatcher dispatcher = Application.Current?.Dispatcher;

            if (dispatcher == null || dispatcher.CheckAccess())
            {
                actionToPerform(this);

                return;
            }

            dispatcher.BeginInvoke(
                new Action(() => actionToPerform(this)),
                DispatcherPriority.Send
            );
        }

        /// <summary>A utility method for clamping the given value to a given range</summary>
        private static double ClampTo(double value, double min, double max)
        {
            if (value < min) { return min; }
            if (value > max) { return max; }
            return value;
        }

        /// <summary>Validates a "milliseconds:torque,milliseconds:torque,..." formatted upshifting time/torque modifier string</summary>
        public static bool ValidateUpshiftingModifiers(string upshiftingModifiers)
        {
            return ParseUpshiftingModifiers(upshiftingModifiers) != null;
        }

        /// <summary>Parses a "milliseconds:torque,milliseconds:torque,..." formatted upshifting time/torque modifier string, returning the parsed values or null if it is invalid</summary>
        internal static (int timeOffset, int tensionModifier)[] ParseUpshiftingModifiers(string upshiftingModifiers)
        {
            if (string.IsNullOrWhiteSpace(upshiftingModifiers))
            {
                Logging.Current.Warn("SABT: The 'Upshifting Timing' field cannot be empty");

                return null;
            }

            Regex modifierPattern = new Regex(
                @"(?<timeOffset>\d+)ms:(?<tensionModifier>\d+)%",
                RegexOptions.Compiled
            );

            string[] modifierPairs = upshiftingModifiers.Split(' ');

            if (modifierPairs.Length < 2)
            {
                Logging.Current.Warn("SABT: The 'Upshifting Timing' field must contain at least two '{milliseconds}ms:{torque}%' pairs, separated by spaces");

                return null;
            }

            const int earliestAllowedTime = 0;
            const int latestAllowedTime = 5000;
            const int lowestAllowedModifier = 0;
            const int highestAllowedModifier = 100;

            var parsedModifiers = new (int timeOffset, int tensionModifier)[modifierPairs.Length];
            int priorTimeOffset = -1;
            bool hasMaximumModifier = false;

            for (int i = 0; i < modifierPairs.Length; i++)
            {
                Match modifierMatch = modifierPattern.Match(modifierPairs[i]);

                if (!modifierMatch.Success)
                {
                    Logging.Current.Warn($"SABT: Modifier {i + 1} within the 'Upshifting Timing' field must be in the format '{{milliseconds}}ms:{{torque}}%' ('{modifierPairs[i]}' given)");

                    return null;
                }

                if (
                    !int.TryParse(modifierMatch.Groups["timeOffset"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int timeOffset) ||
                    !int.TryParse(modifierMatch.Groups["tensionModifier"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tensionModifier)
                )
                {
                    Logging.Current.Warn($"SABT: Modifier {i + 1} within the 'Upshifting Timing' field could not be parsed ('{modifierPairs[i]}' given)");

                    return null;
                }

                if (timeOffset < earliestAllowedTime || timeOffset > latestAllowedTime)
                {
                    Logging.Current.Warn($"SABT: Modifier {i + 1} within the 'Upshifting Timing' field has a milliseconds value outside the allowed range of {earliestAllowedTime} to {latestAllowedTime} ({timeOffset}ms given)");

                    return null;
                }

                if (timeOffset <= priorTimeOffset)
                {
                    Logging.Current.Warn($"SABT: Modifier {i + 1} within the 'Upshifting Timing' field has a milliseconds value smaller than the prior modifier ({timeOffset} given, >{priorTimeOffset}ms required)");

                    return null;
                }

                if (tensionModifier < lowestAllowedModifier || tensionModifier > highestAllowedModifier)
                {
                    Logging.Current.Warn($"SABT: Modifier {i + 1} within the 'Upshifting Timing' field has a torque value outside the allowed range of {lowestAllowedModifier}% to {highestAllowedModifier}% ({tensionModifier}% given)");

                    return null;
                }

                hasMaximumModifier = hasMaximumModifier || tensionModifier == highestAllowedModifier;
                priorTimeOffset = timeOffset;
                parsedModifiers[i] = (timeOffset, tensionModifier);
            }

            if (parsedModifiers[parsedModifiers.Length - 1].tensionModifier != 0)
            {
                Logging.Current.Warn($"SABT: The final modifier within the 'Upshifting Timing' field must have a torque value of 0% ({parsedModifiers[parsedModifiers.Length - 1].tensionModifier}% given)");

                return null;
            }

            if (!hasMaximumModifier)
            {
                Logging.Current.Warn($"SABT: The 'Upshifting Timing' field must contain at least one modifier with a torque value of 100% (use the 'Upshifting Strength' to adjust overall effect strength)");

                return null;
            }

            return parsedModifiers;
        }

        /// <summary>Updates the telemetry value buffer and returns the averaged value</summary>
        private int GetAveragedTelemetryValue(double[] buffer, double newValue, int bufferIndex)
        {
            buffer[bufferIndex] = newValue;
            
            double sum = 0.0;

            foreach (double value in buffer)
            {
                sum += value;
            }
            
            return (int) (sum / buffer.Length);
        }




        public PlotModel TelemetryGraphModel { get; private set; }

        private LineSeries _surgeSeries;
        private LineSeries _swaySeries;
        private LineSeries _heaveSeries;

        private LineSeries _leftWaistSeries;
        private LineSeries _leftShoulderSeries;
        private LineSeries _rightShoulderSeries;
        private LineSeries _rightWaistSeries;

        private LineAnnotation _surgeMinimumAnnotation;
        private LineAnnotation _surgeMaximumAnnotation;
        private LineAnnotation _swayMinimumAnnotation;
        private LineAnnotation _swayMaximumAnnotation;
        private LineAnnotation _heaveMinimumAnnotation;
        private LineAnnotation _heaveMaximumAnnotation;

        private LineAnnotation _targetDividerAnnotation;
        private RectangleAnnotation _leftWaistBarAnnotation;
        private RectangleAnnotation _leftShoulderBarAnnotation;
        private RectangleAnnotation _rightShoulderBarAnnotation;
        private RectangleAnnotation _rightWaistBarAnnotation;

        private LinearAxis _accelerationAxis;
        private LinearAxis _timeAxis;
        private LinearAxis _torqueAxis;
        private LinearAxis _targetAxis;

        private int _plotPointIndex = 0;
        private const int _maximumPlotPoints = 150;
        private const string _accelerationAxisKey = "accelerationAxis";
        private const string _torqueAxisKey = "torqueAxis";
        private const string _targetAxisKey = "targetAxis";

        private DateTime _lastPlotRefresh = DateTime.MinValue;
        private static readonly TimeSpan PlotRefreshInterval = TimeSpan.FromMilliseconds(33);













        /// <summary>Initialises the telemetry graph instance and configures its styling and legends</summary>
        private void InitialiseTelemetryGraph()
        {
            OxyColor lighterBlue = OxyColor.Parse("#119eda");
            OxyColor darkerBlue = OxyColor.Parse("#0b668d");
            OxyColor grey = OxyColor.Parse("#454545");
            OxyColor red = OxyColor.Parse("#f44336");
            OxyColor green = OxyColor.Parse("#357c38");
            OxyColor yellow = OxyColor.Parse("#ffd03a");

            TelemetryGraphModel = new PlotModel {
                Title = " ",
                TextColor = OxyColors.White,
                LegendTextColor = OxyColors.White,
                LegendPlacement = LegendPlacement.Inside,
                LegendPosition = LegendPosition.TopLeft,
                PlotAreaBorderColor = OxyColors.Transparent,
                PlotType = PlotType.XY
            };

            _accelerationAxis = new LinearAxis {
                Key = _accelerationAxisKey,
                Title = "m/s²",
                Position = AxisPosition.Left,
                MajorGridlineStyle = LineStyle.Solid,
                MajorGridlineColor = grey,
                MinorGridlineStyle = LineStyle.Dot,
                MinorGridlineColor = grey,
                TicklineColor = OxyColors.Transparent,
                Minimum = -50,
                Maximum = 70,
                IsPanEnabled = false,
                IsZoomEnabled = false
            };

            _torqueAxis = new LinearAxis
            {
                Key = _torqueAxisKey,
                Title = "%",
                Position = AxisPosition.Right,
                MajorGridlineStyle = LineStyle.None,
                MinorGridlineStyle = LineStyle.None,
                TicklineColor = OxyColors.Transparent,
                Minimum = 0,
                Maximum = 100,
                IsPanEnabled = false,
                IsZoomEnabled = false
            };

            _targetAxis = new LinearAxis
            {
                Key = _targetAxisKey,
                Position = AxisPosition.Bottom,
                Minimum = 0,
                Maximum = 1,
                IsAxisVisible = false,
                IsPanEnabled = false,
                IsZoomEnabled = false,
                StartPosition = 0.90,
                EndPosition = 1.0
            };

            _timeAxis = new LinearAxis
            {
                Position = AxisPosition.Bottom,
                IsAxisVisible = false,
                IsPanEnabled = false,
                IsZoomEnabled = false,
                StartPosition = 0.0,
                EndPosition = 0.9
            };

            TelemetryGraphModel.Axes.Add(_accelerationAxis);
            TelemetryGraphModel.Axes.Add(_torqueAxis);
            TelemetryGraphModel.Axes.Add(_timeAxis);
            TelemetryGraphModel.Axes.Add(_targetAxis);

            _surgeSeries = AddTelemetryLine(_accelerationAxisKey, SLoc.GetValue("SABT_Legend_Surge"), red);
            _surgeMinimumAnnotation = AddThresholdLine(red);
            _surgeMaximumAnnotation = AddThresholdLine(red);

            _swaySeries = AddTelemetryLine(_accelerationAxisKey, SLoc.GetValue("SABT_Legend_Sway"), green);
            _swayMinimumAnnotation = AddThresholdLine(green);
            _swayMaximumAnnotation = AddThresholdLine(green);

            _heaveSeries = AddTelemetryLine(_accelerationAxisKey, SLoc.GetValue("SABT_Legend_Heave"), yellow);
            _heaveMinimumAnnotation = AddThresholdLine(yellow);
            _heaveMaximumAnnotation = AddThresholdLine(yellow);

            _leftWaistSeries = AddTelemetryLine(_torqueAxisKey, SLoc.GetValue("SABT_Legend_LeftWaistTorque"), lighterBlue);
            _leftShoulderSeries = AddTelemetryLine(_torqueAxisKey, SLoc.GetValue("SABT_Legend_LeftShoulderTorque"), lighterBlue);
            _rightShoulderSeries = AddTelemetryLine(_torqueAxisKey, SLoc.GetValue("SABT_Legend_RightShoulderTorque"), darkerBlue);
            _rightWaistSeries = AddTelemetryLine(_torqueAxisKey, SLoc.GetValue("SABT_Legend_RightWaistTorque"), darkerBlue);

            _targetDividerAnnotation = new LineAnnotation
            {
                XAxisKey = _targetAxisKey,
                Type = LineAnnotationType.Vertical,
                Color = grey,
                StrokeThickness = 2,
                LineStyle = LineStyle.Dot,
                X = 0
            };

            _leftWaistBarAnnotation = new RectangleAnnotation
            {
                XAxisKey = _targetAxisKey,
                Fill = lighterBlue,
                Layer = AnnotationLayer.AboveSeries,
                MinimumX = (double) 1 / 13,
                MaximumX = (double) 3 / 13,
                MinimumY = _accelerationAxis.Minimum,
                MaximumY = _accelerationAxis.Minimum
            };

            _leftShoulderBarAnnotation = new RectangleAnnotation
            {
                XAxisKey = _targetAxisKey,
                Fill = lighterBlue,
                Layer = AnnotationLayer.AboveSeries,
                MinimumX = (double) 4 / 13,
                MaximumX = (double) 6 / 13,
                MinimumY = _accelerationAxis.Minimum,
                MaximumY = _accelerationAxis.Minimum
            };

            _rightShoulderBarAnnotation = new RectangleAnnotation
            {
                XAxisKey = _targetAxisKey,
                Fill = darkerBlue,
                Layer = AnnotationLayer.AboveSeries,
                MinimumX = (double) 7 / 13,
                MaximumX = (double) 9 / 13,
                MinimumY = _accelerationAxis.Minimum,
                MaximumY = _accelerationAxis.Minimum
            };

            _rightWaistBarAnnotation = new RectangleAnnotation
            {
                XAxisKey = _targetAxisKey,
                Fill = darkerBlue,
                Layer = AnnotationLayer.AboveSeries,
                MinimumX = (double) 10 / 13,
                MaximumX = (double) 12 / 13,
                MinimumY = _accelerationAxis.Minimum,
                MaximumY = _accelerationAxis.Minimum
            };

            TelemetryGraphModel.Annotations.Add(_targetDividerAnnotation);
            TelemetryGraphModel.Annotations.Add(_leftWaistBarAnnotation);
            TelemetryGraphModel.Annotations.Add(_leftShoulderBarAnnotation);
            TelemetryGraphModel.Annotations.Add(_rightShoulderBarAnnotation);
            TelemetryGraphModel.Annotations.Add(_rightWaistBarAnnotation);

            UpdateTelemetryGraphFilters();
        }

        /// <summary>Redraws the telemetry graph, providing enough time has passed since the last redraw to achieve the desired refresh rate</summary>
        private void RedrawGraph()
        {
            DateTime now = DateTime.UtcNow;
            if (now - _lastPlotRefresh >= PlotRefreshInterval)
            {
                TelemetryGraphModel.InvalidatePlot(true);
                _lastPlotRefresh = now;
            }
        }

        // <summary>Updates the visibility of the various plots</summary>
        private void UpdateTelemetryGraphFilters()
        {
            if (_surgeSeries != null)
            {
                _surgeSeries.IsVisible = Settings.ShowSurgePlot;
                ToggleThresholdlLine(_surgeMinimumAnnotation, Settings.ShowSurgePlot);
                ToggleThresholdlLine(_surgeMaximumAnnotation, Settings.ShowSurgePlot);
            }
            if (_swaySeries != null)
            {
                _swaySeries.IsVisible = Settings.ShowSwayPlot;
                ToggleThresholdlLine(_swayMinimumAnnotation, Settings.ShowSwayPlot);
                ToggleThresholdlLine(_swayMaximumAnnotation, Settings.ShowSwayPlot);
            }
            if (_heaveSeries != null)
            {
                _heaveSeries.IsVisible = Settings.ShowHeavePlot;
                ToggleThresholdlLine(_heaveMinimumAnnotation, Settings.ShowHeavePlot);
                ToggleThresholdlLine(_heaveMaximumAnnotation, Settings.ShowHeavePlot);
            }

            if (_leftWaistSeries != null)
            {
                _leftWaistSeries.IsVisible = Settings.ShowTorquePlot;
            }
            if (_leftShoulderSeries != null)
            {
                _leftShoulderSeries.IsVisible = Settings.ShowTorquePlot;
            }
            if (_rightShoulderSeries != null)
            {
                _rightShoulderSeries.IsVisible = Settings.ShowTorquePlot;
            }
            if (_rightWaistSeries != null)
            {
                _rightWaistSeries.IsVisible = Settings.ShowTorquePlot;
            }

            TelemetryGraphModel.InvalidatePlot(true);

            RedrawGraph();
        }

        /// <summary>Applies the given telemetry data to the telemetry graph and requests (but does not guarantee) a redraw</summary>
        private void UpdateTelemetryGraph(TelemetrySnapshot telemetrySnapshot, double leftwaistTorque, double rightwaistTorque, double leftShoulderTorque, double rightShoulderTorque)
        {
            double x = _plotPointIndex++;

            _surgeSeries.Points.Add(new DataPoint(x, telemetrySnapshot.Surge));
            _swaySeries.Points.Add(new DataPoint(x, telemetrySnapshot.Sway));
            _heaveSeries.Points.Add(new DataPoint(x, telemetrySnapshot.Heave));

            _leftWaistSeries.Points.Add(new DataPoint(x, leftwaistTorque * 100));
            _leftShoulderSeries.Points.Add(new DataPoint(x, leftShoulderTorque * 100));
            _rightShoulderSeries.Points.Add(new DataPoint(x, rightShoulderTorque * 100));
            _rightWaistSeries.Points.Add(new DataPoint(x, rightwaistTorque * 100));

            if (_surgeSeries.Points.Count > _maximumPlotPoints)
            {
                _surgeSeries.Points.RemoveAt(0);
                _swaySeries.Points.RemoveAt(0);
                _heaveSeries.Points.RemoveAt(0);

                _leftWaistSeries.Points.RemoveAt(0);
                _leftShoulderSeries.Points.RemoveAt(0);
                _rightShoulderSeries.Points.RemoveAt(0);
                _rightWaistSeries.Points.RemoveAt(0);
            }

            double leftWaistTorqueClamped = ClampTo(leftwaistTorque, 0.0, 1.0);
            double leftShoulderTorqueClamped = ClampTo(leftShoulderTorque, 0.0, 1.0);
            double rightShoulderTorqueClamped = ClampTo(rightShoulderTorque, 0.0, 1.0);
            double rightWaistTorqueClamped = ClampTo(rightwaistTorque, 0.0, 1.0);

            double graphHeight = _accelerationAxis.Maximum - _accelerationAxis.Minimum;

            _leftWaistBarAnnotation.MinimumY = _accelerationAxis.Minimum;
            _leftWaistBarAnnotation.MaximumY = _accelerationAxis.Minimum + (leftWaistTorqueClamped * graphHeight);

            _leftShoulderBarAnnotation.MinimumY = _accelerationAxis.Minimum;
            _leftShoulderBarAnnotation.MaximumY = _accelerationAxis.Minimum + (leftShoulderTorqueClamped * graphHeight);

            _rightShoulderBarAnnotation.MinimumY = _accelerationAxis.Minimum;
            _rightShoulderBarAnnotation.MaximumY = _accelerationAxis.Minimum + (rightShoulderTorqueClamped * graphHeight);

            _rightWaistBarAnnotation.MinimumY = _accelerationAxis.Minimum;
            _rightWaistBarAnnotation.MaximumY = _accelerationAxis.Minimum + (rightWaistTorqueClamped * graphHeight);

            RedrawGraph();
        }

        /// <summary>Applies the given telemetry thresholds to the telemetry graph and requests (but does not guarantee) a redraw</summary>
        private void UpdateTelemetryGraphThresholds(DeviceSettings settings)
        {
            if (TelemetryGraphModel == null)
            {
                return;
            }

            _surgeMinimumAnnotation.Y = settings.MinimumSurge;
            _surgeMaximumAnnotation.Y = settings.MaximumSurge;
            _swayMinimumAnnotation.Y = settings.MinimumSway;
            _swayMaximumAnnotation.Y = settings.MaximumSway;
            _heaveMinimumAnnotation.Y = settings.MinimumHeave;
            _heaveMaximumAnnotation.Y = settings.MaximumHeave;

            TelemetryGraphModel.InvalidatePlot(true);

            RedrawGraph();
        }

        /// <summary>Adds and returns a new threshold line of the given color to the telemetry graph</summary>
        private LineAnnotation AddThresholdLine(OxyColor color)
        {
            LineAnnotation annotation = new LineAnnotation
            {
                Type = LineAnnotationType.Horizontal,
                Color = color,
                StrokeThickness = 2,
                LineStyle = LineStyle.Dot,
                Y = 0
            };

            TelemetryGraphModel.Annotations.Add(annotation);

            return annotation;
        }

        /// <summary>Toggles the removal/addition of an existing threshold line</summary>
        private void ToggleThresholdlLine(Annotation annotation, bool shouldShow)
        {
            if (annotation == null || TelemetryGraphModel == null)
            {
                return;
            }

            if (TelemetryGraphModel.Annotations.Contains(annotation))
            {
                if (!shouldShow)
                {
                    TelemetryGraphModel.Annotations.Remove(annotation);
                }
            }
            else
            {
                if (shouldShow)
                {
                    TelemetryGraphModel.Annotations.Add(annotation);
                }
            }
        }

        /// <summary>Adds and returns a new telemetry line of the given title, color and style to the telemetry graph</summary>
        private LineSeries AddTelemetryLine(string axisKey, string title, OxyColor color, LineStyle style = LineStyle.Solid)
        {
            LineSeries series = new LineSeries
            {
                YAxisKey = axisKey,
                Title = title,
                Color = color,
                StrokeThickness = 2,
                LineStyle = style
            };

            series.Points.Capacity = _maximumPlotPoints;

            TelemetryGraphModel.Series.Add(series);

            return series;
        }
    }
}
