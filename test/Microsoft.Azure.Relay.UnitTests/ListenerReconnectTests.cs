// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Microsoft.Azure.Relay.UnitTests
{
    using System;
    using System.Collections.Generic;
    using System.Net;
    using System.Net.Http;
    using System.Net.WebSockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    public class ListenerReconnectTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ReconnectTimeoutDisposesTransportAndRetries(bool exposeSocketLate)
        {
            var initial = new TestSocket();
            var stalled = new TestSocket(pending: true) { ExposeSocketLate = exposeSocketLate };
            var retry = new TestSocket();
            var factory = new TestSocketFactory(initial, stalled, retry);
            var listener = CreateListener(TimeSpan.FromMilliseconds(200), factory);
            Exception reconnectError = null;
            int onlineCount = 0;
            listener.Connecting += (sender, args) => reconnectError = listener.LastError;
            listener.Online += (sender, args) => Interlocked.Increment(ref onlineCount);

            await listener.OpenAsync();
            try
            {
                initial.Drop();
                await WithTestTimeout(retry.Receiving.Task);
                await WithTestTimeout(stalled.Canceled.Task);
                if (exposeSocketLate)
                {
                    stalled.CompleteHandshake();
                }

                await WithTestTimeout(stalled.Disposed.Task);
                Assert.IsType<TimeoutException>(reconnectError);
                Assert.True(listener.IsOnline);
                Assert.Equal(3, factory.AttemptCount);
            }
            finally
            {
                stalled.CompleteHandshake();
                await WithTestTimeout(listener.CloseAsync());
            }

            Assert.Equal(2, onlineCount);
        }

        [Fact]
        public async Task ResponseWriteTimeoutDoesNotCancelSharedReconnect()
        {
            var initial = new TestSocket
            {
                FirstMessage = "{\"request\":{\"address\":\"wss://localhost/\",\"id\":\"1\",\"method\":\"GET\",\"requestTarget\":\"/\",\"body\":false}}"
            };
            var pending = new TestSocket(pending: true);
            var listener = CreateListener(TimeSpan.FromSeconds(30), new TestSocketFactory(initial, pending));
            var send = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            listener.RequestHandler = context =>
            {
                context.Response.OutputStream.WriteTimeout = 100;
                listener.Connecting += (s, e) => send.TrySetResult(context.Response.CloseAsync());
                initial.Drop();
            };

            await listener.OpenAsync();
            try
            {
                await WithTestTimeout(pending.Started.Task);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WithTestTimeout(send.Task.Unwrap()));
                Assert.False(pending.Canceled.Task.IsCompleted);
                pending.CompleteHandshake();
                await WithTestTimeout(pending.Receiving.Task);
            }
            finally
            {
                pending.CompleteHandshake();
                await WithTestTimeout(listener.CloseAsync());
            }
        }

        [Fact]
        public async Task ReconnectSupportsInfiniteOperationTimeout()
        {
            var initial = new TestSocket();
            var retry = new TestSocket();
            var listener = CreateListener(TimeSpan.MaxValue, new TestSocketFactory(initial, retry));

            await listener.OpenAsync(CancellationToken.None);
            try
            {
                initial.Drop();
                await WithTestTimeout(retry.Receiving.Task);
                Assert.True(listener.IsOnline);
            }
            finally
            {
                await WithTestTimeout(listener.CloseAsync(CancellationToken.None));
            }
        }

        [Fact]
        public async Task ClosingCancelsPendingReconnectWithoutRetrying()
        {
            var initial = new TestSocket();
            var stalled = new TestSocket(pending: true);
            var factory = new TestSocketFactory(initial, stalled);
            var listener = CreateListener(TimeSpan.FromSeconds(30), factory);

            await listener.OpenAsync();
            try
            {
                initial.Drop();
                await WithTestTimeout(stalled.Started.Task);
                await WithTestTimeout(listener.CloseAsync());
                await WithTestTimeout(stalled.Canceled.Task);

                Assert.True(stalled.Disposed.Task.IsCompleted);
                Assert.False(listener.IsOnline);
                Assert.Equal(2, factory.AttemptCount);
            }
            finally
            {
                stalled.CompleteHandshake();
                await WithTestTimeout(listener.CloseAsync());
            }
        }

        [Fact]
        public async Task InitialOpenStillUsesItsExplicitTimeout()
        {
            var stalled = new TestSocket(pending: true, honorCancellation: true);
            var factory = new TestSocketFactory(stalled);
            var listener = CreateListener(TimeSpan.FromSeconds(30), factory);

            try
            {
                var error = await Assert.ThrowsAsync<RelayException>(
                    () => WithTestTimeout(listener.OpenAsync(TimeSpan.FromMilliseconds(200))));
                Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
                Assert.True(stalled.Canceled.Task.IsCompleted);
                Assert.False(listener.IsOnline);
                Assert.Equal(1, factory.AttemptCount);
            }
            finally
            {
                stalled.CompleteHandshake();
                await WithTestTimeout(listener.CloseAsync());
            }
        }

        static HybridConnectionListener CreateListener(TimeSpan operationTimeout, IClientWebSocketFactory factory)
        {
            var builder = new RelayConnectionStringBuilder
            {
                Endpoint = new Uri("sb://localhost/"),
                EntityPath = Guid.NewGuid().ToString("N"),
                SharedAccessKeyName = "test",
                SharedAccessKey = "test",
                OperationTimeout = operationTimeout
            };

            return new HybridConnectionListener(builder.ToString()) { ClientWebSocketFactory = factory, Proxy = null };
        }

        static TaskCompletionSource<bool> Signal() => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        static async Task WithTestTimeout(Task task)
        {
            using (var cancellation = new CancellationTokenSource())
            {
                var timeout = Task.Delay(TimeSpan.FromSeconds(10), cancellation.Token);
                Assert.Same(task, await Task.WhenAny(task, timeout));
                cancellation.Cancel();
                await task;
            }
        }

        sealed class TestSocketFactory : IClientWebSocketFactory
        {
            readonly Queue<TestSocket> sockets;

            public TestSocketFactory(params TestSocket[] sockets) => this.sockets = new Queue<TestSocket>(sockets);

            public int AttemptCount { get; private set; }

            public IClientWebSocket Create()
            {
                this.AttemptCount++;
                return this.sockets.Dequeue();
            }
        }

        sealed class TestSocket : WebSocket, IClientWebSocket, IClientWebSocketOptions
        {
            readonly TaskCompletionSource<bool> handshake = Signal();
            readonly TaskCompletionSource<WebSocketReceiveResult> receive =
                new TaskCompletionSource<WebSocketReceiveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            readonly bool honorCancellation;

            public TestSocket(bool pending = false, bool honorCancellation = false)
            {
                this.honorCancellation = honorCancellation;
                if (!pending)
                {
                    this.CompleteHandshake();
                }
            }

            public TaskCompletionSource<bool> Started { get; } = Signal();
            public TaskCompletionSource<bool> Canceled { get; } = Signal();
            public TaskCompletionSource<bool> Receiving { get; } = Signal();
            public TaskCompletionSource<bool> Disposed { get; } = Signal();
            public bool ExposeSocketLate { get; set; }
            public string FirstMessage { get; set; }
            public IWebProxy Proxy { get; set; }
            public TimeSpan KeepAliveInterval { get; set; }
            public IClientWebSocketOptions Options => this;
            public HttpResponseMessage Response => null;
            public WebSocket WebSocket => this.ExposeSocketLate && !this.handshake.Task.IsCompleted ? null : this;
            public override WebSocketCloseStatus? CloseStatus => null;
            public override string CloseStatusDescription => null;
            public override string SubProtocol => null;
            public override WebSocketState State => this.Disposed.Task.IsCompleted ? WebSocketState.Closed : WebSocketState.Open;

            public async Task ConnectAsync(Uri uri, CancellationToken cancellationToken)
            {
                using (cancellationToken.Register(() =>
                {
                    this.Canceled.TrySetResult(true);
                    if (this.honorCancellation)
                    {
                        this.handshake.TrySetCanceled();
                    }
                }))
                {
                    this.Started.TrySetResult(true);
                    await this.handshake.Task;
                }
            }

            public void CompleteHandshake() => this.handshake.TrySetResult(true);
            public void Drop() => this.receive.TrySetException(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));
            public override void Abort() => this.Dispose();
            public override void Dispose() => this.Disposed.TrySetResult(true);
            public void AddSubProtocol(string subProtocol) { }
            public void SetBuffer(int receiveBufferSize, int sendBufferSize) { }
            public void SetRequestHeader(string name, string value) { }
            public override Task CloseAsync(WebSocketCloseStatus status, string description, CancellationToken cancellationToken) =>
                this.CloseOutputAsync(status, description, cancellationToken);

            public override Task CloseOutputAsync(WebSocketCloseStatus status, string description, CancellationToken cancellationToken)
            {
                this.receive.TrySetResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, status, description));
                return Task.CompletedTask;
            }

            public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            {
                this.Receiving.TrySetResult(true);
                if (this.FirstMessage != null)
                {
                    int count = Encoding.UTF8.GetBytes(this.FirstMessage, 0, this.FirstMessage.Length, buffer.Array, buffer.Offset);
                    this.FirstMessage = null;
                    return Task.FromResult(new WebSocketReceiveResult(count, WebSocketMessageType.Text, true));
                }

                return this.receive.Task;
            }

            public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool endOfMessage, CancellationToken cancellationToken) =>
                throw new NotSupportedException();
        }
    }
}
