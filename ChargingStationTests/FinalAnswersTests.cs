/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of ChargingStation <https://github.com/OpenChargingCloud/ChargingStation>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Collections.Concurrent;
using System.Net;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.WebSocket;

using cloud.charging.open.protocols.WWCP.Node.TestKit;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A back end whose answer meant no - a 401, a 400, a 404 - is dialled
    /// again after a long while, where it is the only endpoint of its peer:
    /// the password may be set there, the station added there, and a station
    /// in the field must not stay away until somebody restarts it (Achim,
    /// 2026-12-02).
    /// </summary>
    /// <remarks>
    /// Found by the CSMS session's interop test of a real station against a
    /// real CSMS: after a 401 the station never dialled again, and adding it
    /// at the CSMS changed nothing. The while is five minutes at first,
    /// doubled after every such answer in a row, up to an hour; the tests
    /// make it short.
    /// </remarks>
    [TestFixture]
    public class FinalAnswersTests
    {

        #region Data

        private static readonly TimeSpan  Within  = TimeSpan.FromSeconds(20);

        private const           String    States  = "/api/v1/status/connections";

        private String            directory  = "";
        private ChargingStation?  station;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeAStation()
        {
            directory  = TestStations.TemporaryDirectory("final-answers");
            station    = TestStations.New(directory, TestStations.Offline);
        }

        [TearDown]
        public async Task TakeItAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            station = null;

            TestStations.Remove(directory);

        }

        #endregion


        #region TheWhileIsFiveMinutes_AndAtMostAnHour()

        [Test]
        public void TheWhileIsFiveMinutes_AndAtMostAnHour()
        {
            Assert.Multiple(() => {
                Assert.That(station!.FinalAnswerRetry,     Is.EqualTo(TimeSpan.FromMinutes(5)));
                Assert.That(station!.FinalAnswerRetryMax,  Is.EqualTo(TimeSpan.FromHours(1)));
            });
        }

        #endregion

        #region ABackEndThatSaidNo_IsDialledAgain_AndGetsTheStationOnceItTakesIt()

        /// <summary>
        /// 401 at first: refused, said with when it is tried again, on the page
        /// as well - and connected once the back end lets the station in.
        /// </summary>
        [Test]
        public async Task ABackEndThatSaidNo_IsDialledAgain_AndGetsTheStationOnceItTakesIt()
        {

            using var closed  = new ClosedPort();

            closed.HandOver();

            var port          = closed.Number;
            var times         = new ConcurrentQueue<DateTimeOffset>();
            var sayingNo      = SayingNo(port, HTTPStatusCode.Unauthorized, times);

            try
            {

                await sayingNo.Start();

                station!.FinalAnswerRetry     = TimeSpan.FromSeconds(2);
                station!.FinalAnswerRetryMax  = TimeSpan.FromSeconds(2);

                var id    = await Started(port);

                var said  = await Said(id, what => what.Contains("tried again in"));

                Assert.That(said, Does.Contain("401").And.Contain("tried again in 2 s").And.Not.Contain("not tried again"),
                            "A back end that said no was not said to be tried again.");

                using var http = await SignedIn();

                var state = (await GetJSON(http, States))["states"]?[id] as JObject;

                Assert.Multiple(() => {
                    Assert.That(state?["status"]?.Value<String>(), Is.EqualTo("refused"));
                    Assert.That(state?["nextAttemptAt"]?.Type,     Is.EqualTo(JTokenType.Date).Or.EqualTo(JTokenType.String),
                                "The page was not told when it is tried again.");
                });

            }
            finally
            {
                await sayingNo.DisposeAsync();
            }

            // The station added at the back end: it lets it in now.
            await using var takingIt = new WebSocketServer(HTTPPort: port, RequireAuthentication: false, AutoStart: true);

            var connected = await Said(station!.OutboundConnections.Keys.Single(), what => what.StartsWith("Connected", StringComparison.Ordinal));

            Assert.That(connected, Does.StartWith("Connected"),
                        "The station did not get in once its back end let it in.");

        }

        #endregion

        #region TheWhileDoubles_UpToItsMost()

        /// <summary>
        /// One second, then two, then two again: doubled after every answer
        /// that meant no, and never longer than the most.
        /// </summary>
        [Test]
        public async Task TheWhileDoubles_UpToItsMost()
        {

            using var closed  = new ClosedPort();

            closed.HandOver();

            var port          = closed.Number;
            var times         = new ConcurrentQueue<DateTimeOffset>();

            await using var sayingNo = SayingNo(port, HTTPStatusCode.BadRequest, times);

            await sayingNo.Start();

            station!.FinalAnswerRetry     = TimeSpan.FromSeconds(1);
            station!.FinalAnswerRetryMax  = TimeSpan.FromSeconds(2);

            await Started(port);

            var giveUp = DateTimeOffset.UtcNow + Within;

            while (times.Count < 4 && DateTimeOffset.UtcNow < giveUp)
                await Task.Delay(100);

            var at    = times.ToArray();

            Assert.That(at, Has.Length.GreaterThanOrEqualTo(4), $"Dialled {at.Length} time(s) in {Within.TotalSeconds:0} s.");

            var gaps  = Enumerable.Range(1, 3).Select(i => (at[i] - at[i - 1]).TotalSeconds).ToArray();

            Assert.Multiple(() => {
                Assert.That(gaps[0], Is.InRange(0.9, 1.9), "the first while");
                Assert.That(gaps[1], Is.InRange(1.9, 3.5), "the second while, doubled");
                Assert.That(gaps[2], Is.InRange(1.9, 3.5), "the third while, at its most");
            });

        }

        #endregion

        #region AConnectionChanged_IsDialledAtOnce()

        /// <summary>
        /// Somebody who changes the connection does not wait for the while: it
        /// is dialled again at once.
        /// </summary>
        [Test]
        public async Task AConnectionChanged_IsDialledAtOnce()
        {

            using var closed  = new ClosedPort();

            closed.HandOver();

            var port          = closed.Number;
            var times         = new ConcurrentQueue<DateTimeOffset>();

            await using var sayingNo = SayingNo(port, HTTPStatusCode.Unauthorized, times);

            await sayingNo.Start();

            var id = await Started(port);

            Assert.That(await Said(id, what => what.Contains("tried again in 5 min")), Does.Contain("tried again in 5 min"));

            var before = times.Count;

            Assert.That(station!.Connections.TryUpdateConnection(id, I18NString.Create("Says no"), URL.Parse($"ws://127.0.0.1:{port}/cs001"), "CSMS", true, null, null, out var error, HTTPVersion: "1.1"),
                        Is.True, error);

            var giveUp = DateTimeOffset.UtcNow + Within;

            while (times.Count == before && DateTimeOffset.UtcNow < giveUp)
                await Task.Delay(100);

            Assert.That(times.Count, Is.GreaterThan(before), "A changed connection waited for the while.");

        }

        #endregion


        #region AConnectionSavedAsItIs_WhileItWaits_IsDialledAtOnce()

        /// <summary>
        /// Somebody who set it right at the back end and saves the connection
        /// at the station as it is does not wait for the while either: a
        /// connection that waits after an answer that meant no is dialled at
        /// once when it is saved, changed or not (Achim, 2026-12-03).
        /// </summary>
        /// <remarks>
        /// Found by the CSMS session's interop test: saved unchanged, the
        /// connection was said to be changed, and waited the five minutes.
        /// </remarks>
        [Test]
        public async Task AConnectionSavedAsItIs_WhileItWaits_IsDialledAtOnce()
        {

            using var closed  = new ClosedPort();

            closed.HandOver();

            var port          = closed.Number;
            var times         = new ConcurrentQueue<DateTimeOffset>();

            await using var sayingNo = SayingNo(port, HTTPStatusCode.Unauthorized, times);

            await sayingNo.Start();

            var id = await Started(port);

            Assert.That(await Said(id, what => what.Contains("tried again in 5 min")), Does.Contain("tried again in 5 min"));

            var before = times.Count;

            Assert.That(station!.Connections.TryUpdateConnection(id, I18NString.Create("Says no"), URL.Parse($"ws://127.0.0.1:{port}/cs001"),
                                                                 "CSMS", true, null, null, out var error),
                        Is.True, error);

            var giveUp = DateTimeOffset.UtcNow + Within;

            while (times.Count == before && DateTimeOffset.UtcNow < giveUp)
                await Task.Delay(100);

            Assert.That(times.Count, Is.GreaterThan(before), "A connection saved as it was waited for the while.");

        }

        #endregion


        #region (private static) SayingNo(Port, Status, Times)

        /// <summary>
        /// A back end on the given port that answers every handshake with the
        /// given status, and notes when it was asked.
        /// </summary>
        private static HTTPServer SayingNo(IPPort                            Port,
                                           HTTPStatusCode                    Status,
                                           ConcurrentQueue<DateTimeOffset>   Times)
        {

            var server = new HTTPServer(TCPPort: Port);

            server.AddHTTPAPI().AddHandler(
                HTTPMethod.GET,
                HTTPPath.Parse("/cs001"),
                HTTPDelegate: request => {
                    Times.Enqueue(DateTimeOffset.UtcNow);
                    return Task.FromResult(new HTTPResponse.Builder(request) {
                                               HTTPStatusCode  = Status,
                                               Connection      = ConnectionType.Close
                                           }.AsImmutable);
                }
            );

            return server;

        }

        #endregion

        #region (private) Started(Port)

        /// <summary>
        /// The station started with one connection to the given port, and its id.
        /// </summary>
        private async Task<String> Started(IPPort Port)
        {

            Assert.That(station!.Connections.TryAddConnection(
                            I18NString.Create("Says no"),
                            URL.Parse($"ws://127.0.0.1:{Port}/cs001"),
                            "CSMS",
                            true, null, null, out var connection, out var error),
                        Is.True, error);

            var retry     = station.FinalAnswerRetry;
            var retryMax  = station.FinalAnswerRetryMax;

            station = await TestStations.Started(station, directory);

            // Made again from its directory where a port was taken: what the
            // test set goes with it.
            station.FinalAnswerRetry     = retry;
            station.FinalAnswerRetryMax  = retryMax;

            return connection!;

        }

        #endregion

        #region (private) SignedIn() / GetJSON(HTTP, Path)

        private async Task<HttpClient> SignedIn()
        {

            var http      = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true }) {
                                BaseAddress = new Uri(station!.WebInterfaceURL.ToString())
                            };

            var response  = await http.PostAsync(
                                $"{ChargingStation.ExtAPIPath.ToString().TrimEnd('/')}/login",
                                new FormUrlEncodedContent([
                                    new KeyValuePair<String, String>("login",     ChargingStation.DefaultAdminUser.ToString()),
                                    new KeyValuePair<String, String>("password",  station!.GeneratedPassword!)
                                ]));

            Assert.That(response.IsSuccessStatusCode, Is.True, $"Signing in failed with {(Int32) response.StatusCode}.");

            return http;

        }

        private static async Task<JObject> GetJSON(HttpClient HTTP, String Path)
        {

            var response = await HTTP.GetAsync(Path);

            Assert.That(response.IsSuccessStatusCode, Is.True, $"GET {Path} answered {(Int32) response.StatusCode}.");

            return JObject.Parse(await response.Content.ReadAsStringAsync());

        }

        #endregion

        #region (private) Said(Id, Enough)

        private async Task<String> Said(String                 Id,
                                        Func<String, Boolean>  Enough)
        {

            var giveUp = DateTimeOffset.UtcNow + Within;
            var what   = station!.OutboundConnections.GetValueOrDefault(Id) ?? "";

            while (DateTimeOffset.UtcNow < giveUp && !Enough(what))
            {
                await Task.Delay(50);
                what = station.OutboundConnections.GetValueOrDefault(Id) ?? "";
            }

            return what;

        }

        #endregion

    }

}
