using System;
using System.Collections.Concurrent;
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
            if (!connected || message.Length > 8 * 1024 * 1024) return;
            Interlocked.Exchange(ref latestPreview, new PreviewPacket(encoding.GetBytes(message + "\n"), pixels));
        }

        internal void Disconnect()
        {
            lock (clientLock)
            {
                connected = false;
                try { client?.Close(); } catch (SocketException) { }
            }
        }

        void QueueFrame(MemoryStream frame)
        {
            int count = checked((int)frame.Length);
            if (incoming.Count >= 128 || Interlocked.Read(ref incomingBytes) + count > MaxQueuedBytes)
                throw new IOException("File de réception pleine : ralentir la fréquence.");
            // JsonUtility supports background deserialization of these plain data classes.
            var message = LiveLinkJson.Parse(encoding.GetString(frame.GetBuffer(), 0, count));
            Interlocked.Add(ref incomingBytes, count);
            incoming.Enqueue(new Incoming(EventKind.Message, message, count));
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
                    if (running) Error = ex.Message;
                    break;
                }
                try
                {
                    lock (clientLock)
                    {
                        client = listener.AcceptTcpClient();
                        client.NoDelay = true;
                        client.SendTimeout = 2000;
                        client.ReceiveTimeout = 2000;
                        ClearOutgoing();
                        connected = true;
                    }
                    incoming.Enqueue(new Incoming(EventKind.Connected));
                    using (var frame = new MemoryStream())
                    {
                        byte[] buffer = new byte[65536];
                        NetworkStream stream = client.GetStream();
                        while (running && connected)
                        {
                            if (outgoing.TryDequeue(out byte[] bytes))
                            {
                                Interlocked.Add(ref outgoingBytes, -bytes.Length);
                                stream.Write(bytes, 0, bytes.Length);
                            }
                            else
                            {
                                var preview = Interlocked.Exchange(ref latestPreview, null);
                                if (preview != null)
                                {
                                    stream.Write(preview.Header, 0, preview.Header.Length);
                                    if (preview.Pixels != null) stream.Write(preview.Pixels, 0, preview.Pixels.Length);
                                }
                            }
                            if (client.Client.Poll(1000, SelectMode.SelectRead))
                            {
                                int count = stream.Read(buffer, 0, buffer.Length);
                                if (count == 0) break;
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
                                    offset = newline + 1;
                                }
                            }
                            else if (outgoing.IsEmpty && Volatile.Read(ref latestPreview) == null)
                                Thread.Sleep(2);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (running) Error = ex.Message;
                }
                finally
                {
                    Disconnect();
                    ClearOutgoing();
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
            ClearOutgoing();
        }
    }
}
