using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace BlenderUnityLive.Editor
{
    // Only message deserialization runs here. Editor and scene APIs stay on the main thread.
    internal sealed class LocalTransport : IDisposable
    {
        internal enum EventKind { Connected, Disconnected, Message }

        internal readonly struct Incoming
        {
            internal readonly EventKind Kind;
            internal readonly SyncMessage Message;
            internal readonly int Bytes;

            internal Incoming(EventKind kind, SyncMessage message = null, int bytes = 0)
            {
                Kind = kind;
                Message = message;
                Bytes = bytes;
            }
        }

        internal const int MaxFrameBytes = 64 * 1024 * 1024;
        const long MaxQueuedBytes = 128L * 1024 * 1024;
        const int PreviewSocketBuffer = 8 * 1024 * 1024;
        readonly ConcurrentQueue<Incoming> incoming = new ConcurrentQueue<Incoming>();
        readonly ConcurrentQueue<byte[]> outgoing = new ConcurrentQueue<byte[]>();
        sealed class PreviewPacket
        {
            internal readonly byte[] Header, Pixels;

            internal PreviewPacket(byte[] header, byte[] pixels)
            {
                Header = header;
                Pixels = pixels;
            }
        }

        PreviewPacket latestPreview;
        SyncMessage latestLiveTransform;
        internal Action OnWakeNeeded;
        readonly object clientLock = new object();
        readonly UTF8Encoding encoding = new UTF8Encoding(false, true);
        TcpListener listener;
        TcpClient client;
        Thread worker;
        volatile bool running;
        volatile bool connected;
        long incomingBytes;
        long outgoingBytes;
        internal volatile string Error;
        internal bool Connected => connected;

        internal void Start(int port)
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start(1);
            running = true;
            worker = new Thread(Loop) { IsBackground = true, Name = "Blender Unity Live TCP" };
            worker.Start();
        }

        internal bool TryRead(out Incoming message)
        {
            if (!incoming.TryDequeue(out message)) return false;
            Interlocked.Add(ref incomingBytes, -message.Bytes);
            return true;
        }

        internal bool TryTakeLiveTransform(out SyncMessage message)
        {
            message = Interlocked.Exchange(ref latestLiveTransform, null);
            return message != null;
        }

        internal void Send(string message)
        {
            if (!connected) return;
            byte[] bytes = encoding.GetBytes(message + "\n");
            if (bytes.Length > MaxFrameBytes || outgoing.Count >= 16 ||
                Interlocked.Read(ref outgoingBytes) + bytes.Length > MaxQueuedBytes)
            {
                Error = "Envoi trop volumineux : reconnexion nécessaire.";
                Disconnect();
                return;
            }
            Interlocked.Add(ref outgoingBytes, bytes.Length);
            outgoing.Enqueue(bytes);
        }

        internal void SendPreview(string message, byte[] pixels = null)
        {
            if (!connected || message == null) return;
            byte[] header = encoding.GetBytes(message + "\n");
            long totalBytes = header.Length + (long)(pixels?.Length ?? 0);
            if (header.Length > 8 * 1024 * 1024 || totalBytes > MaxFrameBytes) return;
            Interlocked.Exchange(ref latestPreview, new PreviewPacket(header, pixels));
        }

        internal void Disconnect()
        {
            lock (clientLock)
            {
                connected = false;
                try { client?.Close(); }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
                client = null;
            }
        }

        void QueueFrame(MemoryStream frame)
        {
            int count = checked((int)frame.Length);
            if (incoming.Count >= 128 || Interlocked.Read(ref incomingBytes) + count > MaxQueuedBytes)
                throw new IOException("File de réception pleine : ralentir la fréquence.");
            long arrived = Stopwatch.GetTimestamp();
            // JsonUtility supports background deserialization of these plain data classes.
            var message = LiveLinkJson.Parse(encoding.GetString(frame.GetBuffer(), 0, count));
            message.arrived = arrived;
            if (message.type == "live_transform")
            {
                Interlocked.Exchange(ref latestLiveTransform, message);
                OnWakeNeeded?.Invoke();
                return;
            }
            if (message.type == "sync")
                // Any live_transform received before an authoritative sync in the TCP stream is obsolete.
                Interlocked.Exchange(ref latestLiveTransform, null);
            Interlocked.Add(ref incomingBytes, count);
            incoming.Enqueue(new Incoming(EventKind.Message, message, count));
            if (message.type == "preview_camera" || message.type == "sync")
                OnWakeNeeded?.Invoke();
        }

        void ClearOutgoing()
        {
            while (outgoing.TryDequeue(out byte[] bytes)) Interlocked.Add(ref outgoingBytes, -bytes.Length);
            Interlocked.Exchange(ref latestPreview, null);
        }

        void Loop()
        {
            while (running)
            {
                try
                {
                    if (!listener.Pending()) { Thread.Sleep(10); continue; }
                }
                catch (Exception ex)
                {
                    if (running) { Error = ex.Message; running = false; }
                    break;
                }
                try
                {
                    lock (clientLock)
                    {
                        client = listener.AcceptTcpClient();
                        client.NoDelay = true;
                        // Lets a whole raw preview frame leave in one pass instead of trickling through WouldBlock.
                        client.SendBufferSize = PreviewSocketBuffer;
                        client.ReceiveBufferSize = PreviewSocketBuffer;
                        client.Client.Blocking = false;
                        ClearOutgoing();
                        connected = true;
                    }
                    if (incoming.Count >= 128) while (TryRead(out _)) { }
                    incoming.Enqueue(new Incoming(EventKind.Connected));
                    using (var frame = new MemoryStream())
                    {
                        byte[] buffer = new byte[65536];
                        Socket socket = client.Client;
                        byte[] writing = null, previewPixels = null;
                        int written = 0;
                        var sendTimeout = new Stopwatch();
                        while (running && connected)
                        {
                            bool progressed = false;
                            if (writing == null)
                            {
                                if (outgoing.TryDequeue(out writing)) Interlocked.Add(ref outgoingBytes, -writing.Length);
                                else
                                {
                                    var preview = Interlocked.Exchange(ref latestPreview, null);
                                    writing = preview?.Header;
                                    previewPixels = preview?.Pixels;
                                }
                                if (writing != null) sendTimeout.Restart();
                            }
                            if (writing != null)
                            {
                                // Keep reading Blender sync packets even when Blender hasn't drained a frame yet.
                                int sent = socket.Send(writing, written, Math.Min(buffer.Length, writing.Length - written),
                                    SocketFlags.None, out SocketError sendError);
                                if (sendError == SocketError.Success && sent > 0)
                                {
                                    progressed = true;
                                    sendTimeout.Restart();
                                    written += sent;
                                    if (written == writing.Length)
                                    {
                                        writing = previewPixels;
                                        previewPixels = null;
                                        written = 0;
                                    }
                                }
                                else if (sendError != SocketError.WouldBlock || sendTimeout.ElapsedMilliseconds >= 2000)
                                    throw new IOException("Envoi vers Blender interrompu : " + sendError);
                            }
                            int count = socket.Receive(buffer, 0, buffer.Length, SocketFlags.None, out SocketError receiveError);
                            if (receiveError == SocketError.Success)
                            {
                                if (count == 0) break;
                                progressed = true;
                                int offset = 0;
                                while (offset < count)
                                {
                                    int newline = Array.IndexOf(buffer, (byte)10, offset, count - offset);
                                    int length = (newline < 0 ? count : newline) - offset;
                                    if (frame.Length + length > MaxFrameBytes) throw new IOException("Message trop volumineux (64 Mio maximum).");
                                    frame.Write(buffer, offset, length);
                                    if (newline < 0) break;
                                    if (frame.Length > 0) QueueFrame(frame);
                                    frame.SetLength(0);
                                    if (frame.Capacity > 1024 * 1024) frame.Capacity = 0;
                                    offset = newline + 1;
                                }
                            }
                            else if (receiveError != SocketError.WouldBlock) throw new SocketException((int)receiveError);
                            if (!progressed) socket.Poll(2000, SelectMode.SelectRead);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (running && connected) Error = ex.Message;
                }
                finally
                {
                    Disconnect();
                    ClearOutgoing();
                    if (incoming.Count >= 256) while (TryRead(out _)) { }
                    incoming.Enqueue(new Incoming(EventKind.Disconnected));
                }
            }
        }

        public void Dispose()
        {
            running = false;
            Disconnect();
            try { listener?.Stop(); } catch (SocketException) { }
            worker?.Join(2500);
            while (incoming.TryDequeue(out _)) { }
            Interlocked.Exchange(ref latestLiveTransform, null);
            ClearOutgoing();
        }
    }
}
