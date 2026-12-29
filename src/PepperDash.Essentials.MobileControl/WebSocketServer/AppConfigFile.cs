using System;
using System.IO;

namespace PepperDash.Essentials.WebSocketServer
{
    /// <summary>
    /// One of the user app's configuration files, which tells the app the address to connect to.
    /// </summary>
    /// <remarks>
    /// The processor can be running this program before it knows its own address, and the address can change
    /// while it runs. So the file is brought up to date when it is asked for, not only when the program starts.
    /// It is rewritten only when the address changes, so an edit made by hand lasts until then.
    /// </remarks>
    public sealed class AppConfigFile
    {
        private readonly object _lock = new object();
        private readonly string _path;
        private readonly Func<string> _getAddress;
        private readonly Func<string, string> _render;
        private string _writtenFor;

        /// <summary>
        /// Initializes a new instance of the <see cref="AppConfigFile"/> class.
        /// </summary>
        /// <param name="path">Where the file is</param>
        /// <param name="getAddress">The address the app should use now, or null when it is not known</param>
        /// <param name="render">The file's contents for an address</param>
        public AppConfigFile(string path, Func<string> getAddress, Func<string, string> render)
        {
            _path = path;
            _getAddress = getAddress;
            _render = render;
        }

        /// <summary>
        /// Writes the file if the address is known and the file is not already written for it.
        /// </summary>
        /// <param name="fallbackHost">Used when the address is not known: the host a client reached the processor on</param>
        /// <returns>False when no address is known, so there was nothing to write</returns>
        public bool Update(string fallbackHost = null)
        {
            lock (_lock)
            {
                var address = _getAddress();
                if (string.IsNullOrEmpty(address)) address = fallbackHost;
                if (string.IsNullOrEmpty(address)) return false;

                if (address == _writtenFor && File.Exists(_path)) return true;

                File.WriteAllText(_path, _render(address));
                _writtenFor = address;
                return true;
            }
        }

        /// <summary>
        /// Brings the file up to date and reads it. Null when there is no file.
        /// </summary>
        /// <param name="fallbackHost">See <see cref="Update"/></param>
        public byte[] Read(string fallbackHost)
        {
            lock (_lock)
            {
                Update(fallbackHost);
                return File.Exists(_path) ? File.ReadAllBytes(_path) : null;
            }
        }
    }
}
