/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of Open Charging Cloud Charging Station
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

using System.Diagnostics;
using System.Reflection;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.OCPP;
using cloud.charging.open.protocols.OCPP.WebSockets;
using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Connections;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// DNS Push over OCPP (white paper "DNS Push for OCPP", section 4.3), from the
    /// station program to its CSMS and back: the station subscribes at its name
    /// server over its OCPP connection with SubscribeDNS, the CSMS node of WWCP_OCPP
    /// serves it through the push server of a WWCP node - "dns.push" and the zone of
    /// its "dns.ocppResolver" -, and pushes every change of that zone with PushDNS.
    /// </summary>
    /// <remarks>
    /// The push server is a station of its own that is never started, as in
    /// <see cref="DNSOverOCPPEndToEndTests"/>.
    /// </remarks>
    [TestFixture]
    [NonParallelizable]
    public class DNSPushOverOCPPEndToEndTests
    {

        #region Data

        private const String  Records    = """ "csms 300 IN A 10.10.0.1", "lc1 300 IN A 10.10.0.2" """;
        private const String  Moved      = """ "csms 300 IN A 10.10.0.9", "lc1 300 IN A 10.10.0.2" """;

        private String                               directory     = "";
        private ChargingStation?                     station;
        private ChargingStation?                     resolver;
        private OCPPv2_1.CSMS.TestCSMSNode?          csms;
        private OCPPv1_6.TestCentralSystemNode?      centralSystem;
        private OCPPWebSocketServer?                 server;
        private String                               connection    = "";

        /// <summary>
        /// How many SubscribeDNS the CSMS was sent, and how many pushes it sent.
        /// </summary>
        private Int32                                subscribes;
        private Int32                                pushes;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void APushServerAndNothingElse()
        {

            directory   = TestStations.TemporaryDirectory("dns-push-over-ocpp");
            resolver    = TestStations.New(Path.Combine(directory, "resolver"), TestStations.Offline, WithDisplay: false);
            subscribes  = 0;
            pushes      = 0;

            Assert.That(resolver.TryUpdateDNSConfiguration(JObject.Parse(Zone(Records)), out var error), Is.True, error);
            Assert.That(resolver.TryUpdateDNSConfiguration(JObject.Parse("""{ "push": { "enabled": true, "upstream": "none" } }"""), out error), Is.True, error);

        }

        [TearDown]
        public async Task TakeThemAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            if (server is not null)
                await server.Shutdown();

            if (csms is not null)
                await csms.Stop();

            if (centralSystem is not null)
                await centralSystem.Stop();

            if (server is not null)
                await server.DisposeAsync();

            if (resolver is not null)
                await resolver.DisposeAsync();

            station        = null;
            resolver       = null;
            csms           = null;
            centralSystem  = null;
            server         = null;

            TestStations.Remove(directory);

        }

        #endregion


        #region (private static) Zone(Records)

        private static String Zone(String Records)

            => $$"""{ "ocppResolver": { "enabled": true, "zone": { "name": "station.internal", "records": [ {{Records}} ] } } }""";

        #endregion

        #region (private) CSMS21(SubscribeDNS = true) / CentralSystem16()

        /// <summary>
        /// A CSMS node of OCPP 2.1 that answers ResolveDNS and SubscribeDNS through the
        /// push server, which pushes with PushDNS.
        /// </summary>
        private void CSMS21()
        {

            csms    = new OCPPv2_1.CSMS.TestCSMSNode(
                          Id:                NetworkingNode_Id.Parse("csms01"),
                          VendorName:        "GraphDefined",
                          Model:             "A CSMS node",
                          HTTPAPI_Disabled:  true
                      );

            server  = csms.AttachWebSocketServer(
                          RequireAuthentication:  false,
                          DisableWebSocketPings:  true,
                          AutoStart:              true
                      );

            csms.OCPP.IN.OnResolveDNS += async (timestamp, sender, connection, request, cancellationToken) => {

                var served = await resolver!.AnswerResolveDNSAsync(connection, ConnectionUse.OCPP, request.NetworkPath.Source.ToString(), [ "csms01" ],
                                                                   request.Queries, TimeSpan.FromSeconds(request.Timeout ?? 10), request.Via, cancellationToken);

                return served.Answers is not null
                           ? new OCPPv2_1.CSMS.ResolveDNSResponse(request, served.Answers)
                           : new OCPPv2_1.CSMS.ResolveDNSResponse(request, [], OCPPv2_1.Result.SignatureError(served.Refusal));

            };

            csms.OCPP.IN.OnSubscribeDNS += async (timestamp, sender, connection, request, cancellationToken) => {

                Interlocked.Increment(ref subscribes);

                var station = request.NetworkPath.Source;
                var served  = await resolver!.AnswerSubscribeDNSAsync(
                                        connection,
                                        ConnectionUse.OCPP,
                                        station.ToString(),
                                        [.. request.Messages],
                                        async (messages, cancellationToken) => {

                                            Interlocked.Increment(ref pushes);

                                            var response = await csms!.OCPP.OUT.PushDNS(
                                                                     new OCPPv2_1.CSMS.PushDNSRequest(
                                                                         Destination:        SourceRouting.To(station),
                                                                         Messages:           messages,
                                                                         NetworkPath:        NetworkPath.From(csms.Id),
                                                                         CancellationToken:  cancellationToken
                                                                     )
                                                                 );

                                            return response.Result.ResultCode == ResultCode.OK;

                                        },
                                        cancellationToken
                                    );

                return served.Answers is not null
                           ? new OCPPv2_1.CSMS.SubscribeDNSResponse(request, served.Answers)
                           : new OCPPv2_1.CSMS.SubscribeDNSResponse(request, [], OCPPv2_1.Result.SignatureError(served.Refusal));

            };

        }

        /// <summary>
        /// A central system node of OCPP 1.6 that answers ResolveDNS and - unless told
        /// not to - SubscribeDNS as DataTransfer, and pushes as DataTransfer.
        /// </summary>
        private void CentralSystem16(Boolean SubscribeDNS = true)
        {

            centralSystem  = new OCPPv1_6.TestCentralSystemNode(
                                 Id:                      NetworkingNode_Id.Parse("cs01"),
                                 VendorName:              "GraphDefined",
                                 Model:                   "A central system node",
                                 HTTPAPI_Disabled:        true,
                                 HTTPUploadAPI_Disabled:  true
                             );

            server         = centralSystem.AttachWebSocketServer(
                                 RequireAuthentication:  false,
                                 DisableWebSocketPings:  true,
                                 AutoStart:              true
                             );

            centralSystem.OCPP.IN.OnResolveDNS = async (connection, asker, queries, timeout, via, cancellationToken) => {
                var served = await resolver!.AnswerResolveDNSAsync(connection, ConnectionUse.OCPP, asker, [ "cs01" ], queries, TimeSpan.FromSeconds(timeout ?? 10), via, cancellationToken);
                return new ResolveDNSOutcome(served.Answers, served.Refusal);
            };

            // One that knows no SubscribeDNS answers it as any DataTransfer of a vendor
            // it does not know: UnknownVendorId (OCPP 1.6, DataTransfer.conf). The test
            // node's own handler - an echo that rejects every other vendor - goes first.
            if (!SubscribeDNS)
            {

                typeof(OCPPv1_6.NetworkingNode.OCPPWebSocketAdapterIN).
                    GetField(nameof(OCPPv1_6.NetworkingNode.OCPPWebSocketAdapterIN.OnDataTransfer), BindingFlags.Instance | BindingFlags.NonPublic)!.
                    SetValue(centralSystem.OCPP.IN, null);

                centralSystem.OCPP.IN.OnDataTransfer += (timestamp, sender, connection, request, cancellationToken) =>
                    Task.FromResult(new OCPPv1_6.DataTransferResponse(request, OCPPv1_6.DataTransferStatus.UnknownVendorId));

                return;

            }

            centralSystem.OCPP.IN.OnSubscribeDNS = async (connection, asker, messages, cancellationToken) => {

                Interlocked.Increment(ref subscribes);

                var served = await resolver!.AnswerSubscribeDNSAsync(
                                       connection,
                                       ConnectionUse.OCPP,
                                       asker,
                                       messages,
                                       async (pushed, cancellationToken) => {

                                           Interlocked.Increment(ref pushes);

                                           var response = await centralSystem!.OCPP.OUT.DataTransfer(
                                                                    new OCPPv1_6.DataTransferRequest(
                                                                        Destination:        SourceRouting.To(NetworkingNode_Id.Parse(asker)),
                                                                        VendorId:           OCPPv1_6.Vendor_Id. Parse(DNSPushWire.VendorId),
                                                                        MessageId:          OCPPv1_6.Message_Id.Parse(DNSPushWire.PushDNSMessageId),
                                                                        Data:               DNSPushWire.RequestData(pushed),
                                                                        NetworkPath:        NetworkPath.From(centralSystem.Id),
                                                                        CancellationToken:  cancellationToken
                                                                    )
                                                                );

                                           return response.Result.ResultCode == ResultCode.OK &&
                                                  response.Status.ToString() == "Accepted";

                                       },
                                       cancellationToken
                                   );

                return new SubscribeDNSOutcome(served.Answers, served.Refusal);

            };

        }

        #endregion

        #region (private) AStation(Version)

        /// <summary>
        /// The station, connected to the CSMS over the given version and accepted by
        /// it, asking it as its only name server, and subscribing there to the name
        /// of the CSMS in the zone.
        /// </summary>
        private async Task AStation(String Version)
        {

            station = TestStations.New(Path.Combine(directory, "station"), TestStations.Offline, WithDisplay: false);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create($"The CSMS, OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{server!.IPPort}/cs001"), "CSMS", true, null, null,
                                                             out var id, out var error, OCPPVersion: Version),
                        Is.True, error);

            connection = id!;

            Assert.That(station.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                              { "servers": [ { "id": "csms", "transport": "OCPP", "push": true, "ocpp": { "connection": "{{connection}}", "timeoutSeconds": 5 } } ],
                                                                "pushNames": [ "csms.station.internal/A" ],
                                                                "queryTimeoutSeconds": 6, "maxRetries": 0 }
                                                              """), out error),
                        Is.True, error);

            var started = station = await TestStations.Booted(station, Path.Combine(directory, "station"));

            Assert.That(await Within(() => started.OutboundConnections[connection].StartsWith("Connected", StringComparison.Ordinal) &&
                                           started.RegistrationJSON()[Version]?["state"]?.Value<String>() == "Accepted"),
                        Is.True,
                        $"the station did not get connected and accepted: {started.OutboundConnections[connection]}, {started.RegistrationJSON()}");

        }

        #endregion

        #region (private) PushStatus() / Addresses()

        private String PushStatus()
            => station!.DNSConfigurationJSON()["servers"]?[0]?["pushStatus"]?.Value<String>() ?? "";

        private String?[] Addresses()
        {

            var answer = station!.ResolveAsync("csms.station.internal", [ DNSResourceRecordTypes.A ]).GetAwaiter().GetResult();

            return [.. (answer["answers"] as JArray ?? []).Select(record => record["value"]?.Value<String>())];

        }

        #endregion

        #region (private static) Within(Condition)

        private static async Task<Boolean> Within(Func<Boolean> Condition)
        {

            var watch = Stopwatch.StartNew();

            while (!Condition())
            {

                if (watch.Elapsed > TimeSpan.FromSeconds(20))
                    return false;

                await Task.Delay(50);

            }

            return true;

        }

        #endregion


        #region TheStationSubscribesOverOCPP21_AndAChangeOfTheZoneIsPushedAtOnce()

        /// <summary>
        /// The station subscribes at its name server over its OCPP 2.1 connection: one
        /// DSO session at the push server, PushStatus Subscribed. A change of the zone
        /// answers its DNS client at once, long before the TTL of 300 s of what it had
        /// runs out - pushed with PushDNS. Neither message is in the OCPP message log.
        /// </summary>
        [Test]
        public async Task TheStationSubscribesOverOCPP21_AndAChangeOfTheZoneIsPushedAtOnce()
        {

            CSMS21();
            await AStation("2.1");

            Assert.That(await Within(() => PushStatus() == "Subscribed" && resolver!.DNSPushSessionsOverOCPP == 1),
                        Is.True, $"not subscribed: {PushStatus()}, {resolver!.DNSPushSessionsOverOCPP} session(s), {subscribes} SubscribeDNS, {station!.DNSConfigurationJSON()}");

            Assert.That(Addresses(), Is.EqualTo(new[] { "10.10.0.1" }));

            Assert.That(resolver!.TryUpdateDNSConfiguration(JObject.Parse(Zone(Moved)), out var error), Is.True, error);

            Assert.That(await Within(() => Addresses().SequenceEqual([ "10.10.0.9" ])),
                        Is.True, $"the change was not pushed: {String.Join(", ", Addresses())}, {pushes} push(es)");

            var actions = station!.OCPPMessages.Recent(1000).Select(entry => entry.Action).ToArray();

            Assert.Multiple(() => {
                Assert.That(pushes,   Is.GreaterThanOrEqualTo(2),          "the records, and their change");
                Assert.That(actions,  Does.Contain("BootNotification"),    "the OCPP message log logs nothing");
                Assert.That(actions,  Does.Not.Contain("SubscribeDNS"),    "a DNS message is in the OCPP message log");
                Assert.That(actions,  Does.Not.Contain("PushDNS"),         "a DNS message is in the OCPP message log");
            });

        }

        #endregion

        #region TheSameOverOCPP16AsDataTransfer()

        /// <summary>
        /// The same over OCPP 1.6: SubscribeDNS and PushDNS as DataTransfer of the
        /// vendor "cloud.charging.open.dns".
        /// </summary>
        [Test]
        public async Task TheSameOverOCPP16AsDataTransfer()
        {

            CentralSystem16();
            await AStation("1.6");

            Assert.That(await Within(() => PushStatus() == "Subscribed" && resolver!.DNSPushSessionsOverOCPP == 1),
                        Is.True, $"not subscribed: {PushStatus()}, {resolver!.DNSPushSessionsOverOCPP} session(s), {subscribes} SubscribeDNS");

            Assert.That(Addresses(), Is.EqualTo(new[] { "10.10.0.1" }));

            Assert.That(resolver!.TryUpdateDNSConfiguration(JObject.Parse(Zone(Moved)), out var error), Is.True, error);

            Assert.That(await Within(() => Addresses().SequenceEqual([ "10.10.0.9" ])),
                        Is.True, $"the change was not pushed: {String.Join(", ", Addresses())}, {pushes} push(es)");

        }

        #endregion

        #region ACSMSThatKnowsNoSubscribeDNS_IsNotSupported_AndStillAnswers()

        /// <summary>
        /// A central system that knows no SubscribeDNS - a DataTransfer it knows nothing
        /// of - is a name server that knows no DNS Push (T5): PushStatus NotSupported,
        /// and its names are resolved over the same connection as before.
        /// </summary>
        [Test]
        public async Task ACSMSThatKnowsNoSubscribeDNS_IsNotSupported_AndStillAnswers()
        {

            CentralSystem16(SubscribeDNS: false);
            await AStation("1.6");

            Assert.That(await Within(() => PushStatus() == "NotSupported"),
                        Is.True, $"not NotSupported: {PushStatus()}");

            Assert.Multiple(() => {
                Assert.That(Addresses(),                         Is.EqualTo(new[] { "10.10.0.1" }));
                Assert.That(resolver!.DNSPushSessionsOverOCPP,   Is.Zero);
            });

        }

        #endregion

    }

}
