using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NLog;
using Shared.Constants;

namespace XboxGamingBarHelper.IPC
{
    /// <summary>
    /// Named Pipe server for IPC with the widget.
    /// Uses proper ACLs to allow the GoTweaks UWP app package to connect (even when helper is elevated).
    /// </summary>
    public class NamedPipeServer : IDisposable
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        private static extern int DeriveAppContainerSidFromAppContainerName(string pszAppContainerName, out IntPtr ppsidAppContainerSid);

        [DllImport("advapi32.dll")]
        private static extern IntPtr FreeSid(IntPtr pSid);

        /// <summary>
        /// Pipe name - simple name without LOCAL\ prefix
        /// The ACLs handle UWP access permissions
        /// </summary>
        public const string PipeName = "GoTweaksHelper";

        /// <summary>
        /// Full pipe path for display/debugging
        /// </summary>
        public static readonly string FullPipePath = $"\\\\.\\pipe\\{PipeName}";

        private NamedPipeServerStream _pipeServer;
        private StreamReader _reader;
        private StreamWriter _writer;
        private readonly object _writeLock = new object();
        private readonly object _stateLock = new object();
        private CancellationTokenSource _cancellationTokenSource;
        private Task _listenerTask;
        private volatile bool _isDisposed;
        private volatile bool _isConnected;

        /// <summary>
        /// Event raised when a message is received from the widget
        /// </summary>
        public event EventHandler<PipeMessageEventArgs> MessageReceived;

        /// <summary>
        /// Event raised when the widget connects
        /// </summary>
        public event EventHandler Connected;

        /// <summary>
        /// Event raised when the widget disconnects
        /// </summary>
        public event EventHandler Disconnected;

        /// <summary>
        /// Whether a client is currently connected
        /// </summary>
        public bool IsConnected
        {
            get
            {
                var pipe = _pipeServer;
                return _isConnected && pipe != null && pipe.IsConnected;
            }
        }

        /// <summary>
        /// Starts the pipe server and begins listening for connections
        /// </summary>
        public void Start()
        {
            if (_listenerTask != null)
            {
                Logger.Warn("Pipe server already started");
                return;
            }

            _cancellationTokenSource = new CancellationTokenSource();
            _listenerTask = Task.Run(() => ListenLoop(_cancellationTokenSource.Token));
            Logger.Info($"Named pipe server started: {FullPipePath}");
        }

        /// <summary>
        /// Stops the pipe server
        /// </summary>
        public void Stop()
        {
            Logger.Info("Stopping pipe server...");
            _cancellationTokenSource?.Cancel();

            try
            {
                // Force disconnect to unblock WaitForConnection
                lock (_stateLock)
                {
                    _pipeServer?.Dispose();
                }
            }
            catch { }

            try
            {
                _listenerTask?.Wait(TimeSpan.FromSeconds(2));
            }
            catch { }

            _listenerTask = null;
            Logger.Info("Pipe server stopped");
        }

        /// <summary>
        /// Sends a message to the connected widget
        /// </summary>
        public bool SendMessage(string message)
        {
            if (!IsConnected)
            {
                Logger.Debug("Cannot send message - not connected");
                return false;
            }

            NamedPipeServerStream activePipe;
            try
            {
                lock (_writeLock)
                {
                    if (!_isConnected || _writer == null)
                    {
                        return false;
                    }
                    activePipe = _pipeServer;
                    _writer.WriteLine(message);
                    _writer.Flush();
                }
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error($"Error sending message: {ex.Message}");
                HandleDisconnection(_pipeServer);
                return false;
            }
        }

        /// <summary>
        /// Main listen loop - accepts connections and reads messages
        /// </summary>
        private void ListenLoop(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                NamedPipeServerStream currentPipe = null;
                try
                {
                    // Create pipe with security scoped to our UWP package
                    currentPipe = CreatePipeWithSecurity();
                    lock (_stateLock)
                    {
                        _pipeServer = currentPipe;
                    }

                    Logger.Info("Waiting for widget connection...");
                    currentPipe.WaitForConnection();

                    if (cancellationToken.IsCancellationRequested)
                        break;

                    lock (_stateLock)
                    {
                        lock (_writeLock)
                        {
                            _reader = new StreamReader(currentPipe, Encoding.UTF8);
                            _writer = new StreamWriter(currentPipe, Encoding.UTF8) { AutoFlush = false };
                            _isConnected = true;
                        }
                    }

                    Logger.Info("Widget connected via named pipe");
                    Connected?.Invoke(this, EventArgs.Empty);

                    // Read messages until disconnection
                    ReadMessages(currentPipe, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException ex)
                {
                    Logger.Debug($"Pipe IO error (likely disconnect): {ex.Message}");
                }
                catch (Exception ex)
                {
                    Logger.Error($"Pipe server error: {ex.Message}");
                }
                finally
                {
                    // Always dispose currentPipe even if WaitForConnection failed before _isConnected
                    // became true; otherwise maxNumberOfServerInstances=1 spins on "All pipe instances are busy".
                    HandleDisconnection(currentPipe);
                }

                // Brief delay before accepting new connection
                if (!cancellationToken.IsCancellationRequested)
                {
                    Thread.Sleep(100);
                }
            }
        }

        private static SecurityIdentifier TryDerivePackageSid(string packageFamilyName)
        {
            if (string.IsNullOrWhiteSpace(packageFamilyName)) return null;
            IntPtr pSid = IntPtr.Zero;
            try
            {
                int hr = DeriveAppContainerSidFromAppContainerName(packageFamilyName, out pSid);
                if (hr == 0 && pSid != IntPtr.Zero)
                {
                    return new SecurityIdentifier(pSid);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"DeriveAppContainerSidFromAppContainerName failed for '{packageFamilyName}': {ex.Message}");
            }
            finally
            {
                if (pSid != IntPtr.Zero)
                {
                    try { FreeSid(pSid); } catch { }
                }
            }
            return null;
        }

        /// <summary>
        /// Creates the named pipe server with security that allows only the current user and
        /// the GoTweaks MSIX AppContainer package to connect.
        /// </summary>
        private NamedPipeServerStream CreatePipeWithSecurity()
        {
            var pipeSecurity = new PipeSecurity();

            // Allow current user full control
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                WindowsIdentity.GetCurrent().User,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));

            // Allow GoTweaks's specific UWP AppContainer SID (instead of ALL APPLICATION PACKAGES).
            bool addedPackageSid = false;
            var packageSid = TryDerivePackageSid(PackageConstants.PackageFamilyName);
            if (packageSid != null)
            {
                pipeSecurity.AddAccessRule(new PipeAccessRule(
                    packageSid,
                    PipeAccessRights.ReadWrite,
                    AccessControlType.Allow));
                addedPackageSid = true;
            }

            // If running packaged with a different dev PFN, allow that package SID too.
            try
            {
                string runtimePfn = global::Windows.ApplicationModel.Package.Current?.Id?.FamilyName;
                if (!string.IsNullOrEmpty(runtimePfn) &&
                    !string.Equals(runtimePfn, PackageConstants.PackageFamilyName, StringComparison.OrdinalIgnoreCase))
                {
                    var runtimeSid = TryDerivePackageSid(runtimePfn);
                    if (runtimeSid != null)
                    {
                        pipeSecurity.AddAccessRule(new PipeAccessRule(
                            runtimeSid,
                            PipeAccessRights.ReadWrite,
                            AccessControlType.Allow));
                        addedPackageSid = true;
                    }
                }
            }
            catch
            {
                // Expected when running outside MSIX (elevated scheduled task)
            }

            if (!addedPackageSid)
            {
                Logger.Warn("Falling back to ALL APPLICATION PACKAGES pipe ACL (could not derive GoTweaks package SID)");
                var allAppPackagesSid = new SecurityIdentifier("S-1-15-2-1");
                pipeSecurity.AddAccessRule(new PipeAccessRule(
                    allAppPackagesSid,
                    PipeAccessRights.ReadWrite,
                    AccessControlType.Allow));
            }

            // .NET 10: the PipeSecurity overload lives in NamedPipeServerStreamAcl (same arguments).
            return NamedPipeServerStreamAcl.Create(
                PipeName,
                PipeDirection.InOut,
                1, // maxNumberOfServerInstances
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                4096, // inBufferSize
                4096, // outBufferSize
                pipeSecurity);
        }

        /// <summary>
        /// Reads messages from the connected client
        /// </summary>
        private void ReadMessages(NamedPipeServerStream pipe, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested && pipe.IsConnected)
                {
                    var reader = _reader;
                    if (reader == null) break;
                    var line = reader.ReadLine();
                    if (line == null)
                    {
                        // Client disconnected
                        Logger.Info("Widget disconnected (end of stream)");
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        Logger.Debug($"Received: {line.Substring(0, Math.Min(100, line.Length))}...");
                        MessageReceived?.Invoke(this, new PipeMessageEventArgs(line));
                    }
                }
            }
            catch (IOException)
            {
                // Normal disconnection
            }
            catch (ObjectDisposedException)
            {
                // Pipe disposed during disconnect/shutdown
            }
        }

        /// <summary>
        /// Handles client disconnection and always cleans up the pipe instance so no handle leaks.
        /// </summary>
        private void HandleDisconnection(NamedPipeServerStream expectedPipe)
        {
            bool wasConnected;
            StreamReader readerToDispose = null;
            StreamWriter writerToDispose = null;
            NamedPipeServerStream pipeToDispose = null;

            lock (_stateLock)
            {
                // If a newer pipe instance was already opened by ListenLoop, don't tear it down.
                if (expectedPipe != null && _pipeServer != null && !ReferenceEquals(_pipeServer, expectedPipe))
                {
                    pipeToDispose = expectedPipe;
                    wasConnected = false;
                }
                else
                {
                    wasConnected = _isConnected;
                    _isConnected = false;

                    lock (_writeLock)
                    {
                        readerToDispose = _reader;
                        writerToDispose = _writer;
                        pipeToDispose = _pipeServer ?? expectedPipe;
                        _reader = null;
                        _writer = null;
                        _pipeServer = null;
                    }
                }
            }

            if (wasConnected)
            {
                Logger.Info("Widget disconnected");
            }

            try { readerToDispose?.Dispose(); } catch { }
            try { writerToDispose?.Dispose(); } catch { }
            try { pipeToDispose?.Dispose(); } catch { }

            if (wasConnected)
            {
                Disconnected?.Invoke(this, EventArgs.Empty);
            }
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            Stop();
            _cancellationTokenSource?.Dispose();
        }
    }

    /// <summary>
    /// Event args for pipe messages
    /// </summary>
    public class PipeMessageEventArgs : EventArgs
    {
        public string Message { get; }

        public PipeMessageEventArgs(string message)
        {
            Message = message;
        }
    }
}
