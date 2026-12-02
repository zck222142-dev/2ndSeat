using System.Collections.Generic;
using SecondSeat.Control;
using SecondSeat.Core;

namespace SecondSeat.Brains
{
    /// <summary>
    /// What the map brain expects ahead: the "warns ahead of time" brain.
    /// </summary>
    public sealed class Horizon
    {
        /// <summary>Lane centre ahead of the truck, nearest first, with the planned
        /// in-lane offset already applied (e.g. lean to the outside before a big curve).</summary>
        public IReadOnlyList<PathPoint> Path { get; init; }

        /// <summary>Speed the map thinks is comfortable for what's coming (curves, ramps,
        /// speed limit drops), m/s. Never above the posted limit.</summary>
        public double ComfortSpeed { get; init; }

        /// <summary>Short reasons for the phone page, e.g. "tight curve in 300 m".</summary>
        public IReadOnlyList<string> Notes { get; init; }

        /// <summary>False when we're somewhere the map can't guide (complex junction,
        /// off the known roads). The arbiter hands control back.</summary>
        public bool Usable { get; init; }
    }

    public interface IMapBrain
    {
        Horizon Look(TruckState truck);
    }

    /// <summary>
    /// Placeholder until the map is built from the player's own game files.
    ///
    /// Plan (see docs/DESIGN.md):
    ///   1. Share HaulDeck's game-file reader (SectorReader / FullMapBuilder) through a
    ///      common library, so both apps read the map the same way.
    ///   2. Build lanes from road "looks" (lane count, widths) and road curves.
    ///   3. Find the truck's road + lane from its world position and heading.
    ///   4. Walk ahead ~500 m: lane centre points, curvature -> comfort speed.
    ///   Junctions ("prefabs") come later; until then the horizon is Usable = false there.
    /// </summary>
    public sealed class MapBrain : IMapBrain
    {
        public Horizon Look(TruckState truck) => new Horizon
        {
            Path = null,
            ComfortSpeed = truck.SpeedLimit,
            Notes = new[] { "Map not built yet" },
            Usable = false,
        };
    }
}
