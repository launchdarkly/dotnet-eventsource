using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.TestHelpers.HttpTest;
using Xunit;
using Xunit.Abstractions;

using static LaunchDarkly.EventSource.Tests.TestHelpers;

namespace LaunchDarkly.EventSource.Tests
{
    public class EventSourceReconnectingTest : BaseTest
    {
        public EventSourceReconnectingTest(ITestOutputHelper testOutput) : base(testOutput) { }

        [Fact]
        public void ReconnectAfterHttpError()
        {
            HttpStatusCode error1 = HttpStatusCode.BadRequest, error2 = HttpStatusCode.InternalServerError;
            var message = new MessageEvent("put", "hello", _uri);

            var handler = Handlers.Sequential(
                Handlers.Status((int)error1),
                Handlers.Status((int)error2),
                StartStream().Then(WriteEvent(message)).Then(LeaveStreamOpen())
                );

            WithServerAndEventSource(handler, c => c.InitialRetryDelay(TimeSpan.FromMilliseconds(20)), (server, es) =>
            {
                var eventSink = new EventSink(es, _testLogging);
                _ = Task.Run(es.StartAsync);

                var action1 = eventSink.ExpectAction();
                var ex1 = Assert.IsType<EventSourceServiceUnsuccessfulResponseException>(action1.Exception);
                Assert.Equal((int)error1, ex1.StatusCode);

                eventSink.ExpectActions(EventSink.ClosedAction());

                var action2 = eventSink.ExpectAction();
                var ex2 = Assert.IsType<EventSourceServiceUnsuccessfulResponseException>(action2.Exception);
                Assert.Equal((int)error2, ex2.StatusCode);

                eventSink.ExpectActions(
                    EventSink.ClosedAction(),
                    EventSink.OpenedAction(),
                    EventSink.MessageReceivedAction(message)
                    );
            });
        }

        [Fact]
        public void SendMostRecentEventIdOnReconnect()
        {
            var initialEventId = "abc123";
            var eventId1 = "xyz456";
            var message1 = new MessageEvent("put", "this is a test message", eventId1, _uri);

            var handler = Handlers.Sequential(
                StartStream().Then(WriteEvent(message1)),
                StartStream().Then(LeaveStreamOpen())
                );

            WithServerAndEventSource(handler, c => c.InitialRetryDelay(TimeSpan.FromMilliseconds(20)).LastEventId(initialEventId), (server, es) =>
            {
                var eventSink = new EventSink(es, _testLogging);
                _ = Task.Run(es.StartAsync);

                var req1 = server.Recorder.RequireRequest();
                Assert.Equal(initialEventId, req1.Headers["Last-Event-Id"]);

                var req2 = server.Recorder.RequireRequest();
                Assert.Equal(eventId1, req2.Headers["Last-Event-Id"]);
            });
        }

        [Theory]
        [InlineData("id: 2\n")]
        [InlineData("id: 2\ndata: incomplete\n")]
        [InlineData("event: put\nid: 2\ndata: incompl")]
        [InlineData("event: put\ndata: incomplete\nid: 2\n")]
        public void IncompleteEventIsDiscardedOnReconnect(string incompleteEvent)
        {
            var handler = Handlers.Sequential(
                StartStream().Then(WriteEvent("id: 1\ndata: first")).Then(Handlers.WriteChunkString(incompleteEvent)),
                StartStream().Then(WriteEvent("data: second")).Then(LeaveStreamOpen())
                );

            WithServerAndEventSource(handler, c => c.InitialRetryDelay(TimeSpan.FromMilliseconds(20)), (server, es) =>
            {
                var eventSink = new EventSink(es, _testLogging);
                _ = Task.Run(es.StartAsync);

                server.Recorder.RequireRequest();
                var req2 = server.Recorder.RequireRequest();
                Assert.Equal("1", req2.Headers["Last-Event-Id"]);

                // The second event has no name or ID of its own, so it must not inherit them from the incomplete event.
                eventSink.ExpectActions(
                    a => a.Kind == "Error",
                    EventSink.OpenedAction(),
                    EventSink.MessageReceivedAction(new MessageEvent("message", "first", "1", _uri)),
                    EventSink.ClosedAction(),
                    EventSink.OpenedAction(),
                    EventSink.MessageReceivedAction(new MessageEvent("message", "second", "1", _uri))
                    );
            });
        }

        [Fact]
        public void EventIdWithoutDataIsSentOnReconnect()
        {
            var handler = Handlers.Sequential(
                StartStream().Then(WriteEvent("id: 1\ndata: first")).Then(WriteEvent("id: 2")),
                StartStream().Then(LeaveStreamOpen())
                );

            WithServerAndEventSource(handler, c => c.InitialRetryDelay(TimeSpan.FromMilliseconds(20)), (server, es) =>
            {
                _ = Task.Run(es.StartAsync);

                server.Recorder.RequireRequest();
                var req2 = server.Recorder.RequireRequest();
                Assert.Equal("2", req2.Headers["Last-Event-Id"]);
            });
        }

        [Fact]
        public void RetryDelayDurationsShouldIncrease()
        {
            var nAttempts = 3;
            var steps = new List<Handler>();
            steps.Add(StartStream());
            for (var i = 0; i < nAttempts; i++)
            {
                steps.Add(Handlers.WriteChunkString(":hi\n"));
            }
            steps.Add(LeaveStreamOpen());
            var handler = Handlers.Sequential(steps.ToArray());

            var backoffs = new List<TimeSpan>();

            WithServerAndEventSource(handler, c => c.InitialRetryDelay(TimeSpan.FromMilliseconds(100)), (server, es) =>
            {
                _ = new EventSink(es, _testLogging);
                es.Closed += (_, state) =>
                {
                    backoffs.Add(es.BackOffDelay);
                };

                _ = Task.Run(es.StartAsync);

                for (int i = 0; i <= nAttempts; i++)
                {
                    _ = server.Recorder.RequireRequest();
                }
            });

            AssertBackoffsAlwaysIncrease(backoffs, nAttempts);
        }

        [Fact]
        public void CloseBeforeStartAsyncReportsShutdown()
        {
            // Closed fires many times over one instance -- once per connection cycle -- and
            // carries the state it is reporting, so a consumer can tell a per-connection close
            // from a terminal one. Closing before the stream ever started was the one path that
            // shut down silently, leaving no way to observe it.
            using (var es = MakeEventSource(_uri))
            {
                var reported = new List<ReadyState>();
                es.Closed += (_, e) => reported.Add(e.ReadyState);

                es.Close();

                Assert.Equal(new[] { ReadyState.Shutdown }, reported);
                Assert.Equal(ReadyState.Shutdown, es.ReadyState);
            }
        }

        [Fact]
        public void ClosingTwiceReportsShutdownOnce()
        {
            using (var es = MakeEventSource(_uri))
            {
                var reported = new List<ReadyState>();
                es.Closed += (_, e) => reported.Add(e.ReadyState);

                es.Close();
                es.Close();

                // Shutdown is terminal in SetReadyState, so the repeat is silent.
                Assert.Single(reported);
            }
        }

        [Fact]
        public async Task CloseBeforeStartAsyncDoesNotSpin()
        {
            // Close() from the Raw state deliberately does not transition to Shutdown, so a loop
            // that tested only ReadyState would keep running -- and because Close() latches the
            // shutdown token, every backoff wait would return instantly, reconnecting with no
            // pacing at all.
            var handler = Handlers.Status((int)HttpStatusCode.InternalServerError);

            using (var server = HttpServer.Start(handler))
            {
                using (var es = MakeEventSource(server.Uri,
                    c => c.InitialRetryDelay(TimeSpan.FromMilliseconds(10))))
                {
                    var errors = 0;
                    es.Error += (_, __) => Interlocked.Increment(ref errors);

                    es.Close();

                    var streamTask = Task.Run(es.StartAsync);
                    var finished = await Task.WhenAny(streamTask,
                        Task.Delay(TimeSpan.FromSeconds(2)));

                    Assert.Same(streamTask, finished);
                    Assert.InRange(Volatile.Read(ref errors), 0, 1);
                }
            }
        }

        [Fact]
        public async Task CloseInterruptsAPendingBackoffWait()
        {
            // The first attempt fails, so the loop enters a backoff wait long enough that
            // running it to completion would hang the test rather than merely slow it.
            var handler = Handlers.Sequential(
                Handlers.Status((int)HttpStatusCode.InternalServerError),
                StartStream().Then(LeaveStreamOpen())
                );

            using (var server = HttpServer.Start(handler))
            {
                using (var es = MakeEventSource(server.Uri,
                    c => c.InitialRetryDelay(TimeSpan.FromMinutes(10))))
                {
                    var eventSink = new EventSink(es, _testLogging);
                    var streamTask = Task.Run(es.StartAsync);

                    // Waiting for the Closed action means the failed attempt has been reported,
                    // so the loop is at or about to reach the wait.
                    eventSink.ExpectAction();
                    eventSink.ExpectActions(EventSink.ClosedAction());

                    es.Close();

                    var finished = await Task.WhenAny(streamTask,
                        Task.Delay(TimeSpan.FromSeconds(5)));

                    Assert.Same(streamTask, finished);
                }
            }
        }

        [Fact]
        public async Task NoReconnectAttemptIsMadeIfErrorHandlerClosesEventSource()
        {
            var handler = Handlers.Sequential(
                Handlers.Status((int)HttpStatusCode.Unauthorized),
                StartStream().Then(LeaveStreamOpen())
                );

            using (var server = HttpServer.Start(handler))
            {
                using (var es = MakeEventSource(server.Uri))
                {
                    es.Error += (_, e) => es.Close();

                    await es.StartAsync();

                    server.Recorder.RequireRequest();
                    server.Recorder.RequireNoRequests(TimeSpan.FromMilliseconds(100));
                }
            }
        }
    }
}
