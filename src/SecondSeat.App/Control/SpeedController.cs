using System;

namespace SecondSeat.Control
{
    /// <summary>
    /// Turns "go this fast" into throttle / brake. A plain PI controller with a dead band
    /// so it doesn't flick between throttle and brake. Trucks are heavy: brake early, gently.
    /// Starting numbers, to be tuned on test drives.
    /// </summary>
    public sealed class SpeedController
    {
        public double ThrottleGain = 0.25;   // per m/s of error
        public double IntegralGain = 0.03;
        public double BrakeGain = 0.15;
        public double DeadBand = 0.4;        // m/s: inside this, just coast / hold
        public double MaxBrake = 0.35;       // normal driving never brakes harder than this

        private double _integral;

        public (float throttle, float brake) Update(double currentSpeed, double targetSpeed, double dt)
        {
            double error = targetSpeed - currentSpeed;

            if (error > DeadBand)
            {
                _integral = Math.Clamp(_integral + error * dt, 0, 20);
                return ((float)Math.Clamp(error * ThrottleGain + _integral * IntegralGain, 0, 1), 0f);
            }
            if (error < -DeadBand)
            {
                _integral = 0;
                return (0f, (float)Math.Clamp(-error * BrakeGain, 0, MaxBrake));
            }
            // Close enough: hold a little throttle from the integral (keeps speed on flat roads).
            _integral = Math.Max(0, _integral - dt);
            return ((float)Math.Clamp(_integral * IntegralGain, 0, 0.5), 0f);
        }

        public void Reset() => _integral = 0;
    }
}
