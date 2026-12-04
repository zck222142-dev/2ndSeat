using System;

namespace SecondSeat.Core
{
    /// <summary>
    /// One "state" message from the game plugin. Field names match the plugin's JSON.
    /// World coordinates are metres: x east, z south, y up. Heading is 0..1, 0 = north,
    /// counter-clockwise (SCS convention).
    /// </summary>
    public sealed class TruckState
    {
        public string Game { get; set; }
        public bool SdkActive { get; set; }
        public bool Paused { get; set; }
        public bool Engaged { get; set; }       // plugin is armed and accepting drive commands
        public bool InputActive { get; set; }   // game is taking our inputs (its window is in front)

        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; }
        public float Heading { get; set; }
        public float Pitch { get; set; }

        public float Speed { get; set; }        // m/s
        public float SpeedLimit { get; set; }   // m/s, 0 = none
        public float Cruise { get; set; }
        public int Gear { get; set; }

        public float InSteer { get; set; }
        public float InThrottle { get; set; }
        public float InBrake { get; set; }
        public float InClutch { get; set; }
        public float EffSteer { get; set; }
        public float SentSteer { get; set; }    // what the plugin actually fed the game's steering channel
        public float EffThrottle { get; set; }
        public float EffBrake { get; set; }

        public bool ParkingBrake { get; set; }
        public bool BlinkerLeft { get; set; }
        public bool BlinkerRight { get; set; }

        /// <summary>When the app received this (not sent by the plugin).</summary>
        public DateTime ReceivedUtc { get; set; }

        /// <summary>Heading as a 2D direction in world x/z. SCS heading 0 = north (-z), CCW.</summary>
        public (double dx, double dz) Forward
        {
            get
            {
                double a = Heading * 2 * Math.PI;
                return (-Math.Sin(a), -Math.Cos(a));
            }
        }
    }

    /// <summary>What the app asks the plugin to do this frame.</summary>
    public readonly struct DriveCommand
    {
        public readonly float Steer;     // -1..1
        public readonly float Throttle;  // 0..1
        public readonly float Brake;     // 0..1

        public DriveCommand(float steer, float throttle, float brake)
        {
            Steer = Math.Clamp(steer, -1f, 1f);
            Throttle = Math.Clamp(throttle, 0f, 1f);
            Brake = Math.Clamp(brake, 0f, 1f);
        }

        public static readonly DriveCommand Coast = new DriveCommand(0, 0, 0);
    }
}
