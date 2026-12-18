using OxyPlot;
using SimHub;
using SimHub.Plugins.Devices;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Management;
using System.Runtime.CompilerServices;
using System.Runtime.Remoting.Contexts;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using WoteverCommon;
using WoteverCommon.Extensions;
using WoteverLocalization;

namespace User.ActiveBeltTensioner
{
    /// <summary>A representation of the motor control system, which is technically one serial port shared by multiple <see cref="Motor" /> objects</summary>
    public class MotorController : INotifyPropertyChanged, IDisposable
    {
        public event PropertyChangedEventHandler PropertyChanged;

        private void InvokePropertyChange([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        public Motor[] Motors { get; private set; }
        public bool IsBusy {
            get { lock (_actionLock) { return _actionsIdentifiers.Count > 0; } }
        }

        public bool HasDevice
        {
            get { return (_device != null); }
        }

        private bool _hasSingleLeftShoulder = false;
        public bool HasSingleLeftShoulder
        {
            get { return _hasSingleLeftShoulder; }
            private set
            {
                if (_hasSingleLeftShoulder != value)
                {
                    _hasSingleLeftShoulder = value;
                    InvokePropertyChange(nameof(HasSingleLeftShoulder));
                    InvokePropertyChange(nameof(HasShoulder));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        private bool _hasSingleRightShoulder = false;
        public bool HasSingleRightShoulder
        {
            get { return _hasSingleRightShoulder; }
            private set
            {
                if (_hasSingleRightShoulder != value)
                {
                    _hasSingleRightShoulder = value;
                    InvokePropertyChange(nameof(HasSingleRightShoulder));
                    InvokePropertyChange(nameof(HasShoulder));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        private bool _hasPairedLeftShoulder = false;
        public bool HasPairedLeftShoulder
        {
            get { return _hasPairedLeftShoulder; }
            private set
            {
                if (_hasPairedLeftShoulder != value)
                {
                    _hasPairedLeftShoulder = value;
                    InvokePropertyChange(nameof(HasPairedLeftShoulder));
                    InvokePropertyChange(nameof(HasShoulder));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        private bool _hasPairedRightShoulder = false;
        public bool HasPairedRightShoulder
        {
            get { return _hasPairedRightShoulder; }
            private set
            {
                if (_hasPairedRightShoulder != value)
                {
                    _hasPairedRightShoulder = value;
                    InvokePropertyChange(nameof(HasPairedRightShoulder));
                    InvokePropertyChange(nameof(HasShoulder));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        private bool _hasLeftWaist = false;
        public bool HasLeftWaist
        {
            get { return _hasLeftWaist; }
            private set
            {
                if (_hasLeftWaist != value)
                {
                    _hasLeftWaist = value;
                    InvokePropertyChange(nameof(HasLeftWaist));
                    InvokePropertyChange(nameof(HasWaist));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        private bool _hasRightWaist = false;
        public bool HasRightWaist
        {
            get { return _hasRightWaist; }
            private set
            {
                if (_hasRightWaist != value)
                {
                    _hasRightWaist = value;
                    InvokePropertyChange(nameof(HasRightWaist));
                    InvokePropertyChange(nameof(HasWaist));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        public bool HasWaist
        {
            get {
                return (
                    _hasLeftWaist ||
                    _hasRightWaist
                );
            }
        }

        public bool HasShoulder
        {
            get {
                return (
                    _hasSingleLeftShoulder ||
                    _hasPairedLeftShoulder ||
                    _hasSingleRightShoulder ||
                    _hasPairedRightShoulder
                );
            }
        }

        public bool HasWaistAndShoulder
        {
            get
            {
                return (
                    _hasLeftWaist ||
                    _hasRightWaist
                ) && (
                    _hasSingleLeftShoulder ||
                    _hasPairedLeftShoulder ||
                    _hasSingleRightShoulder ||
                    _hasPairedRightShoulder
                );
            }
        }

        public bool HasAnyMappings
        {
            get
            {
                return Motors.Any(motor => motor.Mapping.Key != Motor.MotorMapping.Unused.Key);
            }
        }

        private DeviceInstance[] _devices = new DeviceInstance[0];
        public DeviceInstance[] Devices
        {
            get { return _devices; }
            private set
            {
                if (!ReferenceEquals(_devices, value))
                {
                    _devices = value ?? new DeviceInstance[0];
                    InvokePropertyChange(nameof(Devices));
                }
            }
        }

        private DeviceInstance _device;
        public DeviceInstance Device
        {
            get { return _device; }
            set
            {
                if (!ReferenceEquals(_device, value))
                {
                    Logging.Current.Info("SABT: Changed selected device to `" + (value != null ? value.Name : "null") + "`");

                    _device = value;

                    _plugin.Settings.DeviceIdentifier = _device?.Identifier;

                    InvokePropertyChange(nameof(Device));
                    InvokePropertyChange(nameof(HasDevice));
                }
            }
        }

        private SerialPort _serialPort;
        private readonly ManualResetEventSlim _serialDataReceived = new ManualResetEventSlim(false);

        private readonly DevicePlugin _plugin;
        private readonly List<string> _actionsIdentifiers = new List<string>();
        private long _actionsCounter = 0;
        private readonly object _actionLock = new object();
        private readonly object _serialLock = new object();
        private bool _hasNotifiedOfLicense = false;

        private byte _motorCommandIdentifier = 1;

        private readonly long _motorCommandTicks;
        private long _lastCommandTicks = 0;
        private readonly long _motorQueryTicks;
        private long _lastQueryTicks = 0;

        public MotorController(DevicePlugin plugin)
        {
            _plugin = plugin;

            Motors = new Motor[] {
                new Motor(this, 1),
                new Motor(this, 2),
                new Motor(this, 3),
                new Motor(this, 4),
            };

            _motorCommandTicks = (long)(3.0 * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            _motorQueryTicks = (long)(3000.0 * System.Diagnostics.Stopwatch.Frequency / 1000.0);
        }

        /// <summary>Resets the session diagnostic data for every connected motor</summary>
        public void ResetDiagnostics()
        {
            foreach (Motor motor in Motors)
            {
                motor.ResetDiagnostics();
            }
        }

        /// <summary>Initializes and returns a serial port object with the given port name</summary>
        private SerialPort CreateSerialPort(string portName)
        {
            SerialPort serialPort = new SerialPort(portName, 115200)
            {
                Parity = Parity.None,
                StopBits = StopBits.One,
                ReadTimeout = 10,
                WriteTimeout = 100,
                DtrEnable = false,
                RtsEnable = false,
                NewLine = "\n"
            };

            serialPort.DataReceived += (sender, e) => _serialDataReceived.Set();

            return serialPort;
        }

        /// <summary>Opens the selected serial port; checking motor communication automatically if enabled</summary>
        /// <returns>Whether the serial port was successfully opened</returns>
        public bool Connect()
        {
            StartAction(out string action);

            bool didConnect = false;

            lock (_serialLock)
            {
                if (_serialPort != null && _serialPort.IsOpen)
                {
                    Logging.Current.Info("SABT: Serial port already open on device: " + Device.Name);

                    if (_plugin.IsEnabled)
                    {
                        Check();
                    }

                    EndAction(action);

                    return true;
                }

                if (Device == null)
                {
                    Logging.Current.Warn("SABT: Invalid device selection");

                    EndAction(action);

                    return false;
                }

                try
                {
                    Logging.Current.Info("SABT: Opening serial port on device: " + Device.Name);

                    int retry = 0;
                    const int retries = 10;

                    while (retry < retries)
                    {
                        try
                        {
                            _serialPort?.Dispose();

                            if (Array.IndexOf(SerialPort.GetPortNames(), Device.Port) < 0)
                            {
                                throw new IOException("device port mismatch");
                            }

                            _serialPort = CreateSerialPort(Device.Port);
                            _serialPort.Open();

                            didConnect = true;

                            break;
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            Logging.Current.Warn("SABT: Serial port access failure (" + (retry++) + "/" + retries + "): " + ex.Message);

                            Thread.Sleep(150);
                        }
                        catch (IOException ex)
                        {
                            Logging.Current.Warn("SABT: Serial I/O open failure (" + (retry++) + "/" + retries + "): " + ex.Message);

                            Thread.Sleep(300);
                        }
                        catch (InvalidOperationException ex)
                        {
                            Logging.Current.Warn("SABT: Serial state failure (" + (retry++) + "/" + retries + "): " + ex.Message);

                            Thread.Sleep(150);
                        }
                    }

                    if (!didConnect)
                    {
                        _serialPort?.Dispose();
                        _serialPort = null;
                    }
                }
                catch (Exception exception)
                {
                    Logging.Current.Warn("SABT: Serial communication error (" + exception.Message + ")");

                    ForegroundPrompt.ShowDialog(
                        SLoc.GetValue("SABT_Message_SerialConnectionError") + "\n[[" + exception.Message + "]]",
                        "Prompt.Controller.Board.png",
                        false
                    );
                }
            }

            EndAction(action);

            if (didConnect && _plugin.IsEnabled)
            {
                Check();
            }

            return didConnect;
        }

        /// <summary>Invokes the <see cref="Motor.Check()" /> method on each motor</summary>
        /// <returns>Whether all motors were successfully connected (or marked as unused)</returns>
        public bool Check()
        {
            if (!_plugin.PluginManager.IsSimHubLicenceValid && !_hasNotifiedOfLicense)
            {
                _hasNotifiedOfLicense = true;

                ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_SimHubLicenseRequired"),
                    "Prompt.Telemetry.png",
                    false
                );
            }

            StartAction(out string action);

            bool didConnect = true;

            foreach (Motor motor in Motors)
            {
                didConnect = (motor.Check() || motor.Mapping.Key == Motor.MotorMapping.Unused.Key) && didConnect;
            }

            EndAction(action);

            return didConnect;
        }

        /// <summary>Checks the current configuration to see if the given <see cref="Motor"/> and <see cref="Motor.MotorMapping"/> can be applied</summary>
        /// <returns>Whether the proposed mapping is permitted</returns>
        public bool CanMap(Motor targetMotor, Motor.MotorMapping desiredMotorMapping, bool shouldPrompt = false)
        {
            if (_plugin.IsEnabled && shouldPrompt)
            {
                if (ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_DisableBeforeMappingMotors"),
                    "Prompt.Pulley.png",
                    true
                ))
                {
                    _plugin.IsEnabled = false;
                }
                else
                {
                    return false;
                }
            }

            uint leftShoulderCount = 0;
            uint rightShoulderCount = 0;
            uint leftWaistCount = 0;
            uint rightWaistCount = 0;

            bool exceededShoulderCount = false;
            bool exceededWaistCount = false;

            foreach (Motor motor in Motors)
            {
                byte mappingKey = motor.Mapping.Key;

                if (motor.Identifier == targetMotor.Identifier)
                {
                    mappingKey = desiredMotorMapping.Key;
                }

                if (mappingKey == Motor.MotorMapping.LeftShoulder.Key)
                {
                    exceededShoulderCount |= ++leftShoulderCount > 2;
                }
                else if (mappingKey == Motor.MotorMapping.RightShoulder.Key)
                {
                    exceededShoulderCount |= ++rightShoulderCount > 2;
                }
                else if (mappingKey == Motor.MotorMapping.LeftWaist.Key)
                {
                    exceededWaistCount |= ++leftWaistCount > 1;
                }
                else if (mappingKey == Motor.MotorMapping.RightWaist.Key)
                {
                    exceededWaistCount |= ++rightWaistCount > 1;
                }
            }

            if (exceededShoulderCount)
            {
                ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_TooManyShoulderMotors"),
                    "Prompt.Pulley.png",
                    false
                );

                return false;
            }

            if (exceededWaistCount)
            {
                ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_TooManyWaistMotors"),
                    "Prompt.Pulley.png",
                    false
                );

                return false;
            }

            return true;
        }

        /// <summary>Determines the overall motor configuration and updates the relevant public properties</summary>
        public void Refresh()
        {
            uint leftShoulderCount = 0;
            uint rightShoulderCount = 0;
            uint leftWaistCount = 0;
            uint rightWaistCount = 0;

            foreach (Motor motor in Motors)
            {
                if (motor.Mapping.Key == Motor.MotorMapping.LeftShoulder.Key)
                {
                    leftShoulderCount++;
                }
                else if (motor.Mapping.Key == Motor.MotorMapping.RightShoulder.Key)
                {
                    rightShoulderCount++;
                }
                else if (motor.Mapping.Key == Motor.MotorMapping.LeftWaist.Key)
                {
                    leftWaistCount++;
                }
                else if (motor.Mapping.Key == Motor.MotorMapping.RightWaist.Key)
                {
                    rightWaistCount++;
                }
            }

            HasSingleLeftShoulder = leftShoulderCount == 1;
            HasPairedLeftShoulder = leftShoulderCount == 2;
            HasSingleRightShoulder = rightShoulderCount == 1;
            HasPairedRightShoulder = rightShoulderCount == 2;
            HasLeftWaist = leftWaistCount == 1;
            HasRightWaist = rightWaistCount == 1;
        }

        /// <summary>Releases the controller serial port having (optionally) invoked the <see cref="Motor.Stop()" /> method on each motor</summary>
        public void Disconnect(bool shouldStop = true)
        {
            StartAction(out string action);

            lock (_serialLock)
            {
                if (_serialPort != null && _serialPort.IsOpen)
                {
                    if (shouldStop)
                    {
                        foreach (Motor motor in Motors)
                        {
                            motor.Stop();
                        }
                    }

                    try
                    {
                        _serialPort.Close();
                        _serialPort.Dispose();
                    }
                    catch
                    {
                        Logging.Current.Warn("SABT: Serial port release failure");
                    }
                }
            }

            EndAction(action);
        }

        /// <summary>An alias of <see cref="Disconnect()" /> for the purposes of fulfilling the <see cref="IDisposable" /> interface</summary>
        public void Dispose()
        {
            Disconnect();
        }

        /// <summary>Stops all motor activity immediately; optionally also disabling effects</summary>
        public void Stop(bool disableEffects = false)
        {
            if (_serialPort == null || !_serialPort.IsOpen)
            {
                return;
            }

            StartAction(out string action);

            foreach (Motor motor in Motors)
            {
                motor.Stop();
            }

            EndAction(action);

            if (disableEffects)
            {
                _plugin.IsEnabled = false;
            }
        }

        /// <summary>Sends the given torque values (as fractions of maximum torque) to the motors, cycling through motors to reduce bus conflicts</summary>
        /// <remarks>Periodically checks motor status and applies thermal throttling if necessary</remarks>
        /// <returns>Whether the motor commands were sent successfully (if applicable)</returns>
        public bool? SetTorques(
            double shoulderLeft,
            double shoulderRight,
            double waistLeft,
            double waistRight
        )
        {
            if (_serialPort == null || !_serialPort.IsOpen)
            {
                return false;
            }

            StartAction(out string action);

            long currentTicks = System.Diagnostics.Stopwatch.GetTimestamp();

            if (currentTicks - _lastCommandTicks >= _motorCommandTicks)
            {
                bool hasCommanded = false;

                while (!hasCommanded)
                {
                    // Handle Motor Status
                    Motor motor = Motors.First(m => m.Identifier == _motorCommandIdentifier);

                    if (motor.IsConnected && motor.Mapping.Key != Motor.MotorMapping.Unused.Key)
                    {
                        // Query Motor
                        if (currentTicks - _lastQueryTicks >= _motorQueryTicks)
                        {
                            motor.Query(true);

                            _lastQueryTicks = currentTicks;
                        }

                        // Apply Thermal Throttling (Equally Across Motors)
                        int reducedTemperature = _plugin.Settings.ReducedOutputTemperature;
                        int stoppedTemperature = _plugin.Settings.StoppedOutputTemperature;
                        double thermalMultiplier = 1.0;

                        foreach (Motor otherMotor in Motors)
                        {
                            byte? temperature = otherMotor.Temperature;

                            if (!otherMotor.IsConnected || otherMotor.Mapping.Key == Motor.MotorMapping.Unused.Key || !temperature.HasValue)
                            {
                                continue;
                            }

                            if (temperature.Value >= stoppedTemperature)
                            {
                                thermalMultiplier = 0.0;
                            }
                            else if (temperature.Value >= reducedTemperature)
                            {
                                thermalMultiplier = Math.Min(
                                    thermalMultiplier,
                                    (stoppedTemperature - temperature.Value) / (double)(stoppedTemperature - reducedTemperature)
                                );
                            }
                        }

                        // Update Motor Status
                        if (motor.Temperature >= stoppedTemperature)
                        {
                            motor.Status = Motor.MotorStatus.Overheated;
                        }
                        else if (motor.Temperature >= reducedTemperature)
                        {
                            motor.Status = Motor.MotorStatus.Overheating;
                        }
                        else
                        {
                            motor.Status = Motor.MotorStatus.Connected;
                        }

                        // Map Torque Output
                        double motorTorque = 0.0;

                        if (motor.Mapping.Key == Motor.MotorMapping.LeftShoulder.Key)
                        {
                            motorTorque = shoulderLeft * thermalMultiplier;
                        }
                        else if (motor.Mapping.Key == Motor.MotorMapping.RightShoulder.Key)
                        {
                            motorTorque = shoulderRight * thermalMultiplier;
                        }
                        else if (motor.Mapping.Key == Motor.MotorMapping.LeftWaist.Key)
                        {
                            motorTorque = waistLeft * thermalMultiplier;
                        }
                        else if (motor.Mapping.Key == Motor.MotorMapping.RightWaist.Key)
                        {
                            motorTorque = waistRight * thermalMultiplier;
                        }

                        // Send Command
                        motor.SetTorque(motorTorque);
                        
                        hasCommanded = true;

                        _lastCommandTicks = currentTicks;
                    }

                    // Select Next Motor
                    if (++_motorCommandIdentifier > 4)
                    {
                        hasCommanded = true;

                        _motorCommandIdentifier = 1;
                    }
                }
            }

            EndAction(action);

            return true;
        }

        /// <summary>Records the (optionally) given action name as being in-progress. Uses the parent caller name if omitted</summary>
        /// <remarks>Consult <see cref="IsBusy" /> to check if any actions are in-progress and <see cref="EndAction" /> to mark an action as complete</remarks>
        /// <returns>The identifier of the action</returns>
        private void StartAction(out string action, [CallerMemberName] string name = "")
        {
            lock (_actionLock)
            {
                name = $"{name}:{_actionsCounter++}";

                _actionsIdentifiers.Add(name);

                action = name;
            }
        }

        /// <summary>Marks the given action identifier as complete</summary>
        /// <remarks>Consult <see cref="IsBusy" /> to check if any actions are in-progress and <see cref="EndAction" /> to mark an action as complete</remarks>
        /// <returns>The identifier of the action</returns>
        private void EndAction(string name)
        {
            lock (_actionLock)
            {
                _actionsIdentifiers.Remove(name);
            }
        }

        /// <summary>Discards any bytes currently within serial buffer</summary>
        /// <returns>The number of bytes cleared</returns>
        public int FlushSerialBuffer()
        {
            int bytes = 0;

            if (_serialPort == null)
            {
                return bytes;
            }

            lock (_serialLock)
            {
                try
                {
                    while (_serialPort.BytesToRead > 0)
                    {
                        if (_serialPort.ReadByte() != -1)
                        {
                            bytes++;
                        }
                    }
                }
                catch { }
            }

            return bytes;
        }

        /// <summary>Sends the given bytes over the serial port connection, then waits for a response and populates the given response buffer</summary>
        /// <remarks>The timeout may be customised and the verification of the checksum can be disabled if needed</remarks>
        /// <returns>Whether the motor responded as expected</returns>
        public bool WriteFrameReadFrame(byte[] tx, byte[] rx, int timeout = 5, bool shouldValidate = true, bool shouldLog = false)
        {
            if (_serialPort == null || !_serialPort.IsOpen)
            {
                Logging.Current.Warn("SABT: Serial port is not avaiable or not open");

                return false;
            }

            lock (_serialLock)
            {
                try
                {
                    while (_serialPort.BytesToRead > 0)
                    {
                        _serialPort.ReadByte();
                    }

                    _serialPort.Write(tx, 0, tx.Length);
                }
                catch
                {
                    return false;
                }

                if (shouldLog)
                {
                    Logging.Current.Info("SABT: Motor TX (" + BitConverter.ToString(tx) + ")");
                }

                long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                long timeoutTicks = (long)(timeout * System.Diagnostics.Stopwatch.Frequency / 1000.0);
                int receivedBytes = 0;

                // Only read bytes that have already arrived: a read that has to wait for data relies on the
                // driver applying ReadTimeout, which some Wine versions never do (the read then never returns)
                while (receivedBytes < 10)
                {
                    _serialDataReceived.Reset();

                    int availableBytes = _serialPort.BytesToRead;

                    if (availableBytes > 0)
                    {
                        try
                        {
                            receivedBytes += _serialPort.Read(rx, receivedBytes, Math.Min(availableBytes, 10 - receivedBytes));
                        }
                        catch (TimeoutException)
                        { }

                        continue;
                    }

                    long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - startedAt;

                    if (elapsed > timeoutTicks)
                    {
                        Array.Clear(rx, 0, rx.Length);

                        return false;
                    }

                    // Woken by the DataReceived event; checking again every millisecond in case it's late
                    _serialDataReceived.Wait(1);
                }
            }

            if (shouldLog)
            {
                Logging.Current.Info("SABT: Motor RX (" + BitConverter.ToString(rx) + ")");
            }

            if (shouldValidate)
            {
                byte checksum = Motor.CalculateChecksum(rx, 9);
                byte given = rx[9];
                bool isValid = (given == checksum);

                if (!isValid)
                {
                    if (shouldLog)
                    {
                        Logging.Current.Warn("SABT: Invalid motor response checksum (" + given.ToString("X2") + " != " + checksum.ToString("X2") + ")");
                    }

                    return false;
                }
            }

            return true;
        }
        
        /// <summary>Loads the motor configurations from the persisted plugin settings</summary>
        public void LoadMotorConfigurations()
        {
            Logging.Current.Info("SABT: Loading motor configurations...");

            StartAction(out string action);

            foreach (Motor motor in Motors)
            {
                MotorConfiguration motorConfiguration = _plugin.Settings.MotorConfigurations.FirstOrDefault(m => m.Identifier == motor.Identifier);

                if (motorConfiguration == null)
                {
                    Logging.Current.Warn($"SABT: Using default configuration for motor #{motor.Identifier} ({motor.Mapping.Key}, {motor.Direction.Key})");

                    motorConfiguration = new MotorConfiguration {
                        Identifier = motor.Identifier,
                        Mapping = motor.Mapping.Key,
                        Direction = motor.Direction.Key
                    };

                    _plugin.Settings.MotorConfigurations.Add(motorConfiguration);
                }
                else
                {
                    Logging.Current.Info($"SABT: Using stored configuration for motor #{motor.Identifier} ({motorConfiguration.Identifier}, {motorConfiguration.Mapping}, {motorConfiguration.Direction})");
                }

                motor.Mapping = Motor.MotorMapping.Mappings.DefaultIfEmpty(Motor.MotorMapping.Unused).First(x => x.Key == motorConfiguration.Mapping);
                motor.Direction = Motor.MotorDirection.Directions.DefaultIfEmpty(Motor.MotorDirection.Clockwise).First(x => x.Key == motorConfiguration.Direction);
            }

            EndAction(action);
        }

        public void ClearMotorConfigurations()
        {
            Logging.Current.Info("SABT: Clearing motor configurations...");

            StartAction(out string action);

            foreach (Motor motor in Motors)
            {
                motor.Mapping = Motor.MotorMapping.Unused;
                motor.Direction = Motor.MotorDirection.Clockwise;
                motor.Status = Motor.MotorStatus.Disabled;
            }

            EndAction(action);
        }

        /// <summary>Saves the motor configurations to the persisted plugin settings</summary>
        public void SaveMotorConfigurations()
        {
            Logging.Current.Info("SABT: Saving motor configurations...");

            StartAction(out string action);

            foreach (Motor motor in Motors)
            {
                MotorConfiguration motorConfiguration = _plugin.Settings.MotorConfigurations.FirstOrDefault(m => m.Identifier == motor.Identifier);

                if (motorConfiguration == null)
                {
                    Logging.Current.Warn($"SABT: Missing motor #{motor.Identifier} configuration, creating new entry");

                    motorConfiguration = new MotorConfiguration
                    {
                        Identifier = motor.Identifier
                    };

                    _plugin.Settings.MotorConfigurations.Add(motorConfiguration);
                }

                motorConfiguration.Mapping = motor.Mapping.Key;
                motorConfiguration.Direction = motor.Direction.Key;
            }

            EndAction(action);
        }

        /// <summary>Detects motors connected to the bus by invoking <see cref="Motor.Check" /> on each of the four motor identifiers</summary>
        /// <returns>The number of detected motors</returns>
        public int DetectMotors(bool shouldPrompt = false)
        {
            Logging.Current.Info("SABT: Detecting motors...");

            if (shouldPrompt && !HasDevice)
            {
                ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_NoDeviceDetected"),
                    "Prompt.Controller.Configuration.png",
                    false
                );
                return 0;
            }

            Connect();

            StartAction(out string action);

            // Detect Assigned Motors
            int detectedMotors = 0;

            foreach (Motor motor in Motors)
            {
                if (motor.Check())
                {
                    detectedMotors++;
                }

                motor.IsAssignable = false;
            }

            Logging.Current.Info("SABT: Detected " + detectedMotors + " motors");

            if (detectedMotors >= 0 && detectedMotors <= 1)
            {
                foreach (Motor motor in Motors)
                {
                    motor.IsAssignable = HasDevice;
                }
            }

            EndAction(action);

            return detectedMotors;
        }

        /// <summary>Identifies system devices that match the expected VID/PID for the controller board (or more specifically, the serial bridge we using on it)</summary>
        /// <returns>A list of <see cref="DeviceInstance" /> instances that match the expected parameters</returns>
        public DeviceInstance[] DetectDevices()
        {
            if (Device != null && Devices?.Length > 0)
            {
                return Devices;
            }

            Logging.Current.Info("SABT: Detecting devices...");

            const string vidPid = "VID_1A86&PID_55D3";

            Regex portPattern = new Regex(@"\((COM\d+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

            List<DeviceInstance> devices = new List<DeviceInstance>();

            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                "SELECT Name, Caption, DeviceID, PNPDeviceID FROM Win32_PnPEntity"))
            {
                foreach (ManagementObject mo in searcher.Get())
                {
                    string name = GetPropertyString(mo, "Name") ?? string.Empty;
                    string caption = GetPropertyString(mo, "Caption") ?? string.Empty;
                    string identifier = GetPropertyString(mo, "PNPDeviceID");

                    // Wine's WMI implementation doesn't provide PNPDeviceID, but its DeviceID holds the same value
                    if (string.IsNullOrWhiteSpace(identifier))
                    {
                        identifier = GetPropertyString(mo, "DeviceID") ?? string.Empty;
                    }

                    if (string.IsNullOrWhiteSpace(identifier))
                    {
                        continue;
                    }

                    if (!identifier.Contains(vidPid, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string display = !string.IsNullOrWhiteSpace(name) ? name : caption;
                    Match match = portPattern.Match(display);

                    if (!match.Success)
                    {
                        continue;
                    }

                    devices.Add(new DeviceInstance
                    {
                        Port = match.Groups[1].Value.ToUpperInvariant(),
                        Name = display,
                        Identifier = identifier
                    });
                }
            }

            Devices = devices
                .Where(device => !string.IsNullOrWhiteSpace(device.Port))
                .OrderBy(device => device.Port, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            string selectedPort = Device?.Port;

            if (devices.Count < 1)
            {
                Disconnect();

                Device = null;

                _plugin.Settings.DeviceIdentifier = null;

                return Devices;
            }

            Device = Devices.FirstOrDefault(device => string.Equals(device.Port, selectedPort, StringComparison.OrdinalIgnoreCase))
                ?? Devices.First();

            _plugin.Settings.DeviceIdentifier = _device?.Identifier;

            return Devices;
        }

        /// <summary>Reads a string property from a WMI object, returning null (rather than throwing) if the property doesn't exist</summary>
        /// <param name="managementObject">The WMI object to read from</param>
        /// <param name="propertyName">The name of the property to read (case-insensitive)</param>
        /// <returns>The property value, or null if it is absent or not a string</returns>
        private static string GetPropertyString(ManagementBaseObject managementObject, string propertyName)
        {
            foreach (PropertyData property in managementObject.Properties)
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value as string;
                }
            }

            return null;
        }

        public sealed class DeviceInstance
        {
            public string Port { get; set; }
            public string Name { get; set; }
            public string Identifier { get; set; }
        }
    }
}

public sealed class RelayCommand : ICommand
{
    private readonly Action<object> _execute;
    private readonly Predicate<object> _canExecute;

    public RelayCommand(Action<object> execute, Predicate<object> canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public bool CanExecute(object parameter)
        => _canExecute == null || _canExecute(parameter);

    public void Execute(object parameter)
        => _execute(parameter);

    public event EventHandler CanExecuteChanged
    {
        add { CommandManager.RequerySuggested += value; }
        remove { CommandManager.RequerySuggested -= value; }
    }
}
