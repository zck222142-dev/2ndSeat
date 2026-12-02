namespace SecondSeat.Net
{
    /// <summary>
    /// Phone remote: a small web page on the home network (port 47815) so 2nd|Seat can be
    /// controlled from anywhere in the house. No app to install on the phone.
    ///
    /// Plan: reuse HaulDeck's own PhoneServer (plain TCP + WebSocket, 4-digit pairing code,
    /// no outside code) once it's moved into the shared core library, then give it a
    /// 2nd|Seat page:
    ///   - Engage lane assist / full, and a big STOP button (always sends release first)
    ///   - Set speed and following gap
    ///   - Live status: what the map expects, what vision sees, why it made its last call
    ///   - Warnings: "vision falling behind", "handing control back", resource warnings
    ///
    /// Pairing is required: nobody else on the Wi-Fi can grab the wheel.
    /// </summary>
    public sealed class PhoneServer
    {
        public const int Port = 47815;
    }
}
