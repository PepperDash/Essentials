using Crestron.SimplSharp.CrestronSockets;

// Stand-ins for the Crestron types that only load on a processor. They keep the SDK's namespaces so that
// GenericSecureTcpIpClient.cs, which this project compiles from source, binds to them unchanged.

namespace Crestron.SimplSharp
{
    internal static class CrestronEnvironment
    {
        public static event ProgramStatusEventHandler? ProgramStatusEventHandler;

        public static void RaiseProgramStatus(eProgramStatusEventType status) =>
            ProgramStatusEventHandler?.Invoke(status);
    }

    internal class CrestronQueue<T>(int size)
    {
        private readonly System.Collections.Concurrent.BlockingCollection<T> _items = new(size);

        public bool TryToEnqueue(T item) => _items.TryAdd(item);

        public T Dequeue() => _items.Take();
    }
}

namespace Crestron.SimplSharp.CrestronSockets
{
    internal delegate void SecureTCPClientSocketStatusEventHandler(SecureTCPClient client, SocketStatus status);

    internal delegate void SecureTCPClientConnectCallback(SecureTCPClient client);

    internal delegate void SecureTCPClientReceiveCallback(SecureTCPClient client, int numberOfBytes);

    internal delegate void SecureTCPClientSendCallback(SecureTCPClient client, int numberOfBytes);

    /// <summary>
    /// A secure socket whose far end the test controls. Each connect attempt is recorded in <see cref="Created"/>.
    /// Tests that use it must not run in parallel with each other.
    /// </summary>
    internal sealed class SecureTCPClient : IDisposable
    {
        private static readonly object Sync = new();
        private static readonly List<SecureTCPClient> All = [];

        private SecureTCPClientReceiveCallback? _receive;

        public SecureTCPClient(string address, int port, int bufferSize)
        {
            AddressClientConnectedTo = address;
            PortNumber = port;
            IncomingDataBuffer = new byte[bufferSize];
            lock (Sync) All.Add(this);
        }

        /// <summary>What the next connect attempts end in.</summary>
        public static SocketStatus ConnectResult { get; set; }

        /// <summary>Whether a failed connect raises a status change before its callback.</summary>
        public static bool RaiseStatusOnConnectFailure { get; set; }

        public static IReadOnlyList<SecureTCPClient> Created
        {
            get { lock (Sync) return All.ToArray(); }
        }

        public static void Reset()
        {
            lock (Sync) All.Clear();
            ConnectResult = SocketStatus.SOCKET_STATUS_CONNECTED;
            RaiseStatusOnConnectFailure = false;
        }

        public event SecureTCPClientSocketStatusEventHandler? SocketStatusChange;

        public SocketStatus ClientStatus { get; private set; } = SocketStatus.SOCKET_STATUS_NO_CONNECT;

        public string AddressClientConnectedTo { get; set; }

        public int PortNumber { get; set; }

        public int LocalPortNumberOfClient => 50000;

        public int SocketSendOrReceiveTimeOutInMs { get; set; }

        public byte[] IncomingDataBuffer { get; }

        public int DisposeCount { get; private set; }

        public SocketErrorCodes ConnectToServerAsync(SecureTCPClientConnectCallback callback)
        {
            ClientStatus = ConnectResult;
            if (ClientStatus == SocketStatus.SOCKET_STATUS_CONNECTED || RaiseStatusOnConnectFailure)
                SocketStatusChange?.Invoke(this, ClientStatus);
            callback(this);
            return SocketErrorCodes.SOCKET_OPERATION_PENDING;
        }

        public SocketErrorCodes ReceiveDataAsync(SecureTCPClientReceiveCallback callback)
        {
            _receive = callback;
            return SocketErrorCodes.SOCKET_OPERATION_PENDING;
        }

        public SocketErrorCodes SendDataAsync(byte[] data, int length, SecureTCPClientSendCallback callback)
        {
            callback(this, length);
            return SocketErrorCodes.SOCKET_OK;
        }

        public SocketErrorCodes SendData(byte[] data, int length) => SocketErrorCodes.SOCKET_OK;

        /// <summary>Raises the status change on the calling thread, while the owner is still in its own clean-up.</summary>
        public SocketErrorCodes DisconnectFromServer()
        {
            SetStatus(SocketStatus.SOCKET_STATUS_NO_CONNECT);
            return SocketErrorCodes.SOCKET_OK;
        }

        /// <summary>The far end closes the connection and the socket reports the new status.</summary>
        public void DropFromFarEnd() => SetStatus(SocketStatus.SOCKET_STATUS_BROKEN_REMOTELY);

        /// <summary>The far end closes the connection and the pending receive ends with no data.</summary>
        public void EndReceiveWithNoData() => _receive!(this, 0);

        public void Dispose() => DisposeCount++;

        private void SetStatus(SocketStatus status)
        {
            if (ClientStatus == status) return;
            ClientStatus = status;
            SocketStatusChange?.Invoke(this, status);
        }
    }
}
