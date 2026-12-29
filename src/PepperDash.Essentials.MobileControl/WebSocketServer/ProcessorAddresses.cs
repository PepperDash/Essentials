using System;
using System.Net;

namespace PepperDash.Essentials.WebSocketServer
{
    /// <summary>
    /// The processor's own addresses, as last known. After a power cut the program can start before the network
    /// has given the processor an address, so these are read again while it runs.
    /// </summary>
    public sealed class ProcessorAddresses
    {
        private readonly Func<string> _readLan;
        private readonly Func<string> _readControlSubnet;
        private readonly Func<string> _readControlSubnetMask;

        /// <summary>
        /// Initializes a new instance of the <see cref="ProcessorAddresses"/> class. Each function returns null when
        /// the processor cannot say.
        /// </summary>
        public ProcessorAddresses(Func<string> readLan, Func<string> readControlSubnet, Func<string> readControlSubnetMask)
        {
            _readLan = readLan;
            _readControlSubnet = readControlSubnet;
            _readControlSubnetMask = readControlSubnetMask;
        }

        /// <summary>The LAN address, or null when it has not been known yet</summary>
        public string Lan { get; private set; }

        /// <summary>The Control Subnet address, or null when there is none</summary>
        public IPAddress ControlSubnet { get; private set; }

        /// <summary>The Control Subnet mask, or null when there is none</summary>
        public IPAddress ControlSubnetMask { get; private set; }

        /// <summary>
        /// Reads the addresses again. One that cannot be read keeps its last value, so a link that drops for a moment
        /// is not a change.
        /// </summary>
        /// <returns>True if any address changed</returns>
        public bool Refresh()
        {
            var changed = false;

            var lan = _readLan();
            if (!string.IsNullOrEmpty(lan) && lan != Lan)
            {
                Lan = lan;
                changed = true;
            }

            if (IPAddress.TryParse(_readControlSubnet() ?? "", out var address) &&
                IPAddress.TryParse(_readControlSubnetMask() ?? "", out var mask) &&
                (!address.Equals(ControlSubnet) || !mask.Equals(ControlSubnetMask)))
            {
                ControlSubnetMask = mask;
                ControlSubnet = address;
                changed = true;
            }

            return changed;
        }
    }
}
