using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using MonitorPlugin;

namespace HuaweiSharePlugin
{
    internal sealed class PanelServer : IDisposable
    {
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly Task _worker;

        public PanelServer(string id, Action<PanelRequest> dispatch) =>
            _worker = Task.Run(() => ListenAsync(id, dispatch, _stop.Token));

        private static async Task ListenAsync(string id, Action<PanelRequest> dispatch, CancellationToken stop)
        {
            var security = new PipeSecurity();
            using (var identity = WindowsIdentity.GetCurrent())
                security.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using (var pipe = new NamedPipeServerStream(PanelChannel.Name(id), PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security))
                    using (stop.Register(pipe.Dispose))
                    {
                        await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
                        using (timeout.Token.Register(pipe.Dispose))
                        using (var data = new MemoryStream())
                        {
                            timeout.CancelAfter(TimeSpan.FromSeconds(2));
                            byte[] bytes = new byte[4096];
                            bool oversized = false;
                            while (true)
                            {
                                int read = await pipe.ReadAsync(bytes, 0, bytes.Length, timeout.Token).ConfigureAwait(false);
                                if (read == 0) break;
                                if (data.Length + read > PanelChannel.MaxRequestBytes) { oversized = true; break; }
                                data.Write(bytes, 0, read);
                            }
                            if (data.Length == 0 || oversized) continue;
                            data.Position = 0;
                            var request = Protocol.Read<PanelRequest>(data);
                            if (request != null && !stop.IsCancellationRequested) dispatch(request);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException
                    || ex is ObjectDisposedException || ex is OperationCanceledException
                    || ex is System.Runtime.Serialization.SerializationException || ex is System.Xml.XmlException)
                {
                    if (!stop.IsCancellationRequested) await Task.Delay(50).ConfigureAwait(false);
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _worker.ContinueWith(_ => _stop.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
