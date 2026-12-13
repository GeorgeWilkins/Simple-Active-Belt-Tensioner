using SimHub;
using System;
using User.ActiveBeltTensioner.Effects;

namespace User.ActiveBeltTensioner
{
    /// <summary>Physics-based force calculator that models driver and vehicle body dynamic to belt tension output</summary>
    public class PhysicsForceCalculator
    {
        /// <summary>A representation of the physical configuration of a belt</summary>
        public struct BeltGeometry
        {
            /// <summary>TODO</summary>
            public double DistanceFromCenter { get; set; }

            /// <summary>The belt angle relative to the vehicle (with directly vertical from floor to roof being 0 degrees)</summary>
            public double DegreesFromVertical { get; set; }

            /// <summary>The <see cref="DegreesFromVertical" /> value in radians</summary>
            public double RadiansFromVertical => DegreesFromVertical * Math.PI / 180.0;
        }

        /// <summary>A representation of a three-dimensional acceleration vector</summary>
        private struct AccelerationVector
        {
            public double X { get; set; } // Surge
            public double Y { get; set; } // Sway
            public double Z { get; set; } // Heave

            public AccelerationVector(double x, double y, double z)
            {
                X = x;
                Y = y;
                Z = z;
            }

            public static AccelerationVector operator +(AccelerationVector a, AccelerationVector b)
                => new AccelerationVector(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

            public static AccelerationVector operator -(AccelerationVector a, AccelerationVector b)
                => new AccelerationVector(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

            public static AccelerationVector operator *(AccelerationVector a, double scalar)
                => new AccelerationVector(a.X * scalar, a.Y * scalar, a.Z * scalar);

            //public double Magnitude => Math.Sqrt(X * X + Y * Y + Z * Z);
        }

        private BeltGeometry _leftWaist;
        private BeltGeometry _rightWaist;

        private DeviceSettings _settings;

        private readonly EffectPipeline _effectPipeline;

        public PhysicsForceCalculator(DeviceSettings settings)
        {
            _effectPipeline = new EffectPipeline(this);

            ApplySettings(settings);
        }

        /// <summary>Applies the given <see cref="DeviceSettings" /> to the relevant internal properties</summary>
        public void ApplySettings(DeviceSettings settings)
        {
            _settings = settings;

            _leftWaist = new BeltGeometry
            {
                DegreesFromVertical = settings.WaistBeltDegreesFromVertical * -1.0,
            };

            _rightWaist = new BeltGeometry
            {
                DegreesFromVertical = settings.WaistBeltDegreesFromVertical,
            };
        }

        /// <summary>Applies force calculations to the given <see cref="TelemetrySnapshot" />, using the seat angle for shoulder belts and the vehicle-frame belt angle for waist belts</summary>
        public void CalculateForcesAndTorques(
            TelemetrySnapshot telemetrySnapshot,
            double millisecondsSinceLastUpdate,
            out double leftShoulderTarget,
            out double rightShoulderTarget,
            out double leftWaistTarget,
            out double rightWaistTarget
        )
        {
            // Check Game State
            if (telemetrySnapshot.IsActive)
            {
                // Map Game Telemetry To Vehicle Acceleration
                AccelerationVector vehicleAcceleration = new AccelerationVector(
                    telemetrySnapshot.Surge,
                    telemetrySnapshot.Sway,
                    telemetrySnapshot.Heave
                );

                // Normalize (-1.0 To +1.0) Using Mapped Telemetry Ranges
                AccelerationVector normalizedAcceleration = new AccelerationVector(
                    NormalizeAcceleration(vehicleAcceleration.X, _settings.MinimumSurge, _settings.MaximumSurge, _settings.SurgeInverted),
                    NormalizeAcceleration(vehicleAcceleration.Y, _settings.MinimumSway, _settings.MaximumSway, _settings.SwayInverted),
                    NormalizeAcceleration(vehicleAcceleration.Z, _settings.MinimumHeave, _settings.MaximumHeave, _settings.HeaveInverted)
                );

                // Translate Vehicle Acceleration To Seat Acceleration (Accounting For Angle)
                AccelerationVector seatAcceleration = TranslateToSeatFrameOfReference(normalizedAcceleration);

                // Calculate Belt Tensions
                CalculateShoulderBeltTensions(seatAcceleration, out leftShoulderTarget, out rightShoulderTarget);
                CalculateWaistBeltTensions(normalizedAcceleration, out leftWaistTarget, out rightWaistTarget);

                // Apply Additional Effects
                BeltTensionTargets beltTensionTargets = new BeltTensionTargets(
                    leftShoulderTarget,
                    rightShoulderTarget,
                    leftWaistTarget,
                    rightWaistTarget
                );

                _effectPipeline.Apply(
                    _settings,
                    telemetrySnapshot,
                    millisecondsSinceLastUpdate,
                    ref beltTensionTargets
                );

                leftShoulderTarget = beltTensionTargets.LeftShoulder;
                rightShoulderTarget = beltTensionTargets.RightShoulder;
                leftWaistTarget = beltTensionTargets.LeftWaist;
                rightWaistTarget = beltTensionTargets.RightWaist;
            }
            else
            {
                // Apply Idle Tension While In-Menus
                leftShoulderTarget = _settings.IdleTension / 100.0;
                rightShoulderTarget = _settings.IdleTension / 100.0;
                leftWaistTarget = _settings.IdleTension / 100.0;
                rightWaistTarget = _settings.IdleTension / 100.0;
            }

            // Apply Strength Biases
            leftShoulderTarget *= (_settings.LeftShoulderBias / 100.0);
            rightShoulderTarget *= (_settings.RightShoulderBias / 100.0);
            leftWaistTarget *= (_settings.LeftWaistBias / 100.0);
            rightWaistTarget *= (_settings.RightWaistBias / 100.0);
        }

        /// <summary>Changes the frame of reference from the vehicle to the driver seat, accounting for its angle relative to the vehicle's vertical axis</summary>
        private AccelerationVector TranslateToSeatFrameOfReference(AccelerationVector acceleration)
        {
            double seatRadiansFromVertical = _settings.SeatRadiansFromVertical;
            double cos = Math.Cos(seatRadiansFromVertical);
            double sin = Math.Sin(seatRadiansFromVertical);

            double rotatedX = acceleration.X * cos - acceleration.Z * sin;
            double rotatedZ = acceleration.X * sin + acceleration.Z * cos;

            return new AccelerationVector(rotatedX, acceleration.Y, rotatedZ);
        }

        /// <summary>Converts a 0-200 strength slider to gain where 100 = 1.0x</summary>
        private static double PercentageToGain(double percentage)
        {
            return Clamp(percentage, 0.0, 200.0) / 100.0;
        }

        /// <summary>Returns the calculated tension for a shoulder belt, based on the given acceleration vector and force gain values</summary>
        private void CalculateShoulderBeltTensions(AccelerationVector acceleration, out double leftShoulderTarget, out double rightShoulderTarget)
        {
            AccelerationVector adjustedAcceleration = new AccelerationVector(
                acceleration.X * PercentageToGain(_settings.ShoulderSurgeGain),
                acceleration.Y * PercentageToGain(_settings.ShoulderSwayGain),
                acceleration.Z * PercentageToGain(_settings.ShoulderHeaveGain)
            );

            double leftForceComponent = adjustedAcceleration.X - adjustedAcceleration.Y - adjustedAcceleration.Z;
            double rightForceComponent = adjustedAcceleration.X + adjustedAcceleration.Y - adjustedAcceleration.Z;

            leftShoulderTarget = MapForceComponentToTension(Clamp(leftForceComponent, -1.0, 1.0));
            rightShoulderTarget = MapForceComponentToTension(Clamp(rightForceComponent, -1.0, 1.0));
        }

        /// <summary>Returns the calculated tension for a waist belt, based on the given acceleration vector, belt angle and force gain values</summary>
        private void CalculateWaistBeltTensions(AccelerationVector acceleration, out double leftWaistTarget, out double rightWaistTarget)
        {
            AccelerationVector adjustedAcceleration = new AccelerationVector(
                acceleration.X * PercentageToGain(_settings.WaistSurgeGain),
                acceleration.Y * PercentageToGain(_settings.WaistSwayGain),
                acceleration.Z * PercentageToGain(_settings.WaistHeaveGain)
            );

            double leftBeltCos = Math.Cos(_leftWaist.RadiansFromVertical);
            double rightBeltCos = Math.Cos(_rightWaist.RadiansFromVertical);
            
            double leftBeltSin = Math.Sin(_leftWaist.RadiansFromVertical);
            double rightBeltSin = Math.Sin(_rightWaist.RadiansFromVertical);

            double leftSurgeComponent = -adjustedAcceleration.X * Math.Abs(leftBeltSin);
            double rightSurgeComponent = -adjustedAcceleration.X * Math.Abs(rightBeltSin);

            double leftSwayComponent = 0.0;
            double rightSwayComponent = 0.0;

            if (Math.Abs(leftBeltSin) > 0.01)
            {
                leftSwayComponent = (adjustedAcceleration.Y * -leftBeltSin) / Math.Abs(leftBeltSin);
            }
            if (Math.Abs(rightBeltSin) > 0.01)
            {
                rightSwayComponent = (adjustedAcceleration.Y * -rightBeltSin) / Math.Abs(rightBeltSin);
            }

            double leftHeaveComponent = -adjustedAcceleration.Z * leftBeltCos;
            double rightHeaveComponent = -adjustedAcceleration.Z * rightBeltCos;

            double leftForceComponent = leftSurgeComponent + leftSwayComponent + leftHeaveComponent;
            double rightForceComponent = rightSurgeComponent + rightSwayComponent + rightHeaveComponent;

            leftWaistTarget = MapForceComponentToTension(Clamp(leftForceComponent, -1.0, 1.0));
            rightWaistTarget = MapForceComponentToTension(Clamp(rightForceComponent, -1.0, 1.0));
        }

        private double MapForceComponentToTension(double forceComponent)
        {
            // Map To Tension Range
            double minimumTension = _settings.RestingTension / 100.0;
            double maximumTension = _settings.MaximumTension / 100.0;
            double baseTension = minimumTension;
            double finalTension;

            if (forceComponent > 0)
            {
                // Positive (Minimum ~ Maximum)
                finalTension = baseTension + (forceComponent * (maximumTension - baseTension));
            }
            else
            {
                // Negative (Minimum ~ Zero)
                finalTension = baseTension + (forceComponent * baseTension);
            }

            return Clamp(finalTension, 0.0, maximumTension);
        }

        /// <summary>Normalizes the given acceleration value to -1.0 to +1.0, relative to the given range (optionally inverting sign)</summary>
        private static double NormalizeAcceleration(double value, double minimum, double maximum, bool shouldInvert = false)
        {
            double multiplier = shouldInvert ? -1.0 : 1.0;

            if (value >= 0)
            {
                return multiplier * (
                    (maximum > 0) ? Clamp(value / maximum, 0.0, 1.0) : 0.0
                );
            }
            else
            {
                return multiplier * (
                    (minimum < 0) ? Clamp(value / Math.Abs(minimum), -1.0, 0.0) : 0.0
                );
            }
        }

        /// <summary>Clamps the given value to the given minimum and maximum values</summary>
        private static double Clamp(double value, double minimum, double maximum)
        {
            return Math.Max(minimum, Math.Min(maximum, value));
        }
    }
}
