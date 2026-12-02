using System;

namespace SecondSeat.Brains
{
    /// <summary>
    /// What vision sees right now: the "makes final calls" brain.
    /// </summary>
    public sealed class VisionReport
    {
        public DateTime CapturedUtc { get; init; }

        /// <summary>0..1: how sure vision is about this frame overall. Low = glare, rain, night, unknown scene.</summary>
        public float Confidence { get; init; }

        /// <summary>Truck's sideways offset from the seen lane centre, metres (left positive). Null if lanes not seen.</summary>
        public float? LaneOffset { get; init; }

        /// <summary>Vehicle ahead in our lane: distance (m) and closing speed (m/s, positive = getting closer).</summary>
        public float? LeadDistance { get; init; }
        public float? LeadClosingSpeed { get; init; }
        public bool LeadBrakeLights { get; init; }

        /// <summary>Someone moving into our lane.</summary>
        public bool CutIn { get; init; }

        /// <summary>Red / amber light ahead and its rough distance.</summary>
        public bool StopLight { get; init; }
        public float? StopLightDistance { get; init; }

        /// <summary>Wreck, police, stopped traffic, anything that means "slow right down".</summary>
        public bool Hazard { get; init; }
        public string HazardKind { get; init; }
    }

    public interface IVisionBrain : IDisposable
    {
        /// <summary>Newest report, or null if vision isn't running.</summary>
        VisionReport Latest { get; }

        /// <summary>Frames processed per second over the last few seconds.</summary>
        double FramesPerSecond { get; }

        void Start();
    }

    /// <summary>
    /// Placeholder. Plan (see docs/DESIGN.md):
    ///   - Capture the game window with Windows' own screen capture (Windows.Graphics.Capture).
    ///   - Run a small detection model on the GPU through ONNX Runtime / DirectML
    ///     (Microsoft's, so first-party). The model is trained by us on our own recorded drives.
    ///   - Report lanes, lead vehicle, brake lights, traffic lights, hazards.
    /// Until then it reports nothing, and the arbiter won't allow speed control.
    /// </summary>
    public sealed class VisionBrain : IVisionBrain
    {
        public VisionReport Latest => null;
        public double FramesPerSecond => 0;
        public void Start() { }
        public void Dispose() { }
    }
}
