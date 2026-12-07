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
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Server;
using org.GraphDefined.Vanaheimr.Hermod.WebSocket;

using cloud.charging.open.protocols.OCPP;
using cloud.charging.open.protocols.OCPP.WebSockets;
using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Logins;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The criteria of chapter 11 of the white paper "DNS over OCPP", from the
    /// station program to its CSMS and back: the station asks its name server
    /// over its OCPP connection, the CSMS node of WWCP_OCPP answers it through
    /// the resolver of a WWCP node - its "dns.ocppResolver" with a zone of its
    /// own, held to the limits of a rights profile - as the CSMS program does.
    /// </summary>
    /// <remarks>
    /// The resolver is a station of its own that is never started: a WWCP node
    /// with nothing but its configuration, which is all the resolver needs.
    /// The CSMS is reached over ws://, over wss:// - with a certificate for
    /// 127.0.0.1 issued by a CA the station keeps as a root for its OCPP
    /// connections - and over ssh://.
    /// </remarks>
    [TestFixture]
    [NonParallelizable]
    public class DNSOverOCPPEndToEndTests
    {

        #region Data

        private const String  Zone       = """{ "enabled": true, "zone": { "name": "station.internal", "records": [ "csms 300 IN A 10.10.0.1", "csms 300 IN AAAA 2001:db8::1", "lc1 300 IN A 10.10.0.2" ] } }""";

        private String                               directory     = "";
        private ChargingStation?                     station;
        private ChargingStation?                     resolver;
        private OCPPv2_1.CSMS.TestCSMSNode?          csms;
        private OCPPv1_6.TestCentralSystemNode?      centralSystem;
        private OCPPWebSocketServer?                 server;
        private SshCSMS?                             sshCSMS;
        private DNSServer?                           nameServer;
        private String                               connection    = "";

        /// <summary>
        /// Whether the CSMS is reached over wss://, and the CA and the
        /// certificate of the CSMS it then has.
        /// </summary>
        private Boolean                              overTLS;
        private X509Certificate2?                    ca;
        private X509Certificate2?                    leaf;

        /// <summary>
        /// What the CSMS was asked: one entry per request, its queries.
        /// </summary>
        private readonly List<Int32>                 requests      = [];

        /// <summary>
        /// The limits the CSMS holds the station to.
        /// </summary>
        private ResolveDNSLimits?                    limits;

        /// <summary>
        /// What the resolver logged.
        /// </summary>
        private readonly List<String>                logged        = [];

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void AResolverAndNothingElse()
        {

            directory  = TestStations.TemporaryDirectory("dns-over-ocpp");
            resolver   = TestStations.New(Path.Combine(directory, "resolver"), TestStations.Offline, WithDisplay: false);
            limits     = null;
            overTLS    = false;

            lock (requests)
                requests.Clear();

            lock (logged)
                logged.Clear();

            resolver.Log.OnLogged += entry => { lock (logged) logged.Add(entry.Message); };

            Assert.That(resolver.TryUpdateDNSConfiguration(JObject.Parse($$"""{ "ocppResolver": {{Zone}} }"""), out var error), Is.True, error);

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
            {
                // What a back end said of itself is kept for the process, and this one is gone.
                WebSocketAlternativeServices.Forget(URL.Parse($"wss://127.0.0.1:{server.IPPort}/cs001"));
                await server.DisposeAsync();
            }

            if (sshCSMS is not null)
                await sshCSMS.DisposeAsync();

            if (nameServer is not null)
                await nameServer.Stop();

            if (resolver is not null)
                await resolver.DisposeAsync();

            ca?.  Dispose();
            leaf?.Dispose();

            sshCSMS        = null;
            nameServer     = null;
            ca             = null;
            leaf           = null;

            station        = null;
            resolver       = null;
            csms           = null;
            centralSystem  = null;
            server         = null;

            TestStations.Remove(directory);

        }

        #endregion


        #region (private) Answer(Asker, Queries, Timeout, Via)

        /// <summary>
        /// What the CSMS answers: what its resolver serves the station, held to
        /// the limits of the station's rights profile.
        /// </summary>
        private Task<ResolveDNSServed> Answer(String                 Asker,
                                              IReadOnlyList<Byte[]>  Queries,
                                              Byte?                  Timeout,
                                              IReadOnlyList<String>  Via)
        {

            lock (requests)
                requests.Add(Queries.Count);

            return resolver!.AnswerResolveDNSAsync(Asker,
                                                   Asker,
                                                   limits is null ? null : [ limits ],
                                                   [ "csms01" ],
                                                   null,
                                                   Queries,
                                                   TimeSpan.FromSeconds(Timeout ?? 10),
                                                   Via);

        }

        private Int32[] Requests()
        {
            lock (requests)
                return [.. requests];
        }

        #endregion

        #region (private) Certificates()

        /// <summary>
        /// The CA of the operator and the certificate of the CSMS it issued,
        /// for 127.0.0.1: what the CSMS shows over wss://.
        /// </summary>
        private X509Certificate2 Certificates()
        {

            if (leaf is not null)
                return leaf;

            using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var caRequest   = new CertificateRequest("CN=The operator's CA", caKey, HashAlgorithmName.SHA256);
            caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            ca              = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));

            using var key   = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request     = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
            var names       = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(System.Net.IPAddress.Loopback);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.1") ], false));
            request.CertificateExtensions.Add(names.Build());

            using var issued   = request.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30), Guid.NewGuid().ToByteArray());
            using var withKey  = issued.CopyWithPrivateKey(key);
            leaf               = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx, "x"), "x", X509KeyStorageFlags.UserKeySet);

            return leaf;

        }

        #endregion

        #region (private) CSMS21(OverTLS = false) / CentralSystem16(OverTLS = false)

        /// <summary>
        /// A CSMS node of OCPP 2.1 that answers ResolveDNS through the resolver,
        /// over ws:// or wss://.
        /// </summary>
        private void CSMS21(Boolean OverTLS = false)
        {

            overTLS = OverTLS;

            csms    = new OCPPv2_1.CSMS.TestCSMSNode(
                          Id:                NetworkingNode_Id.Parse("csms01"),
                          VendorName:        "GraphDefined",
                          Model:             "A CSMS node",
                          HTTPAPI_Disabled:  true
                      );

            server  = csms.AttachWebSocketServer(
                          RequireAuthentication:      false,
                          DisableWebSocketPings:      true,
                          ServerCertificateSelector:  OverTLS ? (tcpServer, tcpClient) => Certificates() : null,
                          AutoStart:                  true
                      );

            csms.OCPP.IN.OnResolveDNS += async (timestamp, sender, connection, request, cancellationToken) => {

                var served = await Answer(request.NetworkPath.Source.ToString(), request.Queries, request.Timeout, request.Via);

                return served.Answers is not null
                           ? new OCPPv2_1.CSMS.ResolveDNSResponse(request, served.Answers)
                           : new OCPPv2_1.CSMS.ResolveDNSResponse(request, [], OCPPv2_1.Result.SignatureError(served.Refusal));

            };

        }

        /// <summary>
        /// A central system node of OCPP 1.6 that answers ResolveDNS, as
        /// DataTransfer, through the resolver, over ws:// or wss://.
        /// </summary>
        private void CentralSystem16(Boolean OverTLS = false)
        {

            overTLS        = OverTLS;

            centralSystem  = new OCPPv1_6.TestCentralSystemNode(
                                 Id:                      NetworkingNode_Id.Parse("cs01"),
                                 VendorName:              "GraphDefined",
                                 Model:                   "A central system node",
                                 HTTPAPI_Disabled:        true,
                                 HTTPUploadAPI_Disabled:  true
                             );

            server         = centralSystem.AttachWebSocketServer(
                                 RequireAuthentication:      false,
                                 DisableWebSocketPings:      true,
                                 ServerCertificateSelector:  OverTLS ? (tcpServer, tcpClient) => Certificates() : null,
                                 AutoStart:                  true
                             );

            centralSystem.OCPP.IN.OnResolveDNS = async (connection, asker, queries, timeout, via, cancellationToken) => {
                var served = await Answer(asker, queries, timeout, via);
                return new ResolveDNSOutcome(served.Answers, served.Refusal);
            };

        }

        #endregion

        #region (private) AStation(Version, DNS = null, Boot = true)

        /// <summary>
        /// The station, connected to the CSMS over the given version, asking
        /// it as its only name server - accepted by it, unless told not to ask.
        /// Over wss:// the station keeps the CA of the CSMS as a root for its
        /// OCPP connections.
        /// </summary>
        private async Task AStation(String   Version,
                                    String?  DNS    = null,
                                    Boolean  Boot   = true,
                                    String   Host   = "127.0.0.1")
        {

            station = TestStations.New(Path.Combine(directory, "station"), TestStations.Offline, WithDisplay: false);

            String? error;

            if (overTLS)
                Assert.That(station.Certificates.Import(System.Text.Encoding.ASCII.GetBytes(ca!.ExportCertificatePem()),
                                                        CertificateKind.TLSRoot, null, "The operator's CA", null, out _, out error),
                            Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create($"The CSMS, OCPP {Version}"), URL.Parse($"{(overTLS ? "wss" : "ws")}://{Host}:{server!.IPPort}/cs001"), "CSMS", true, null, null,
                                                             out var id, out error, OCPPVersion: Version),
                        Is.True, error);

            connection = id!;

            Assert.That(station.TryUpdateDNSConfiguration(JObject.Parse(DNS ?? $$"""
                                                              { "servers": [ { "id": "csms", "transport": "OCPP", "ocpp": { "connection": "{{connection}}", "timeoutSeconds": 5 } } ],
                                                                "queryTimeoutSeconds": 6, "maxRetries": 0 }
                                                              """), out error),
                        Is.True, error);

            var started = station = Boot
                                        ? await TestStations.Booted (station, Path.Combine(directory, "station"))
                                        : await TestStations.Started(station, Path.Combine(directory, "station"));

            Assert.That(await Within(() => started.OutboundConnections[connection].StartsWith("Connected", StringComparison.Ordinal) &&
                                           (!Boot || started.RegistrationJSON()[Version]?["state"]?.Value<String>() == "Accepted")),
                        Is.True,
                        $"the station did not get connected{(Boot ? " and accepted" : "")}: {started.OutboundConnections[connection]}, {started.RegistrationJSON()}");

        }

        #endregion

        #region (private) ANameServer(params Records)

        /// <summary>
        /// A name server of its own beside the CSMS, over TCP on 127.0.0.1,
        /// authoritative for "station.internal" - the zone of the resolver of
        /// the CSMS - with records of its own; its port.
        /// </summary>
        private async Task<IPPort> ANameServer(params String[] Records)
        {

            var origin  = DomainName.Parse("station.internal.");
            var zone    = new InMemoryDNSZone().
                              AddZoneFileString("station.internal. 300 IN SOA ns.station.internal. hostmaster.station.internal. 1 3600 600 86400 300", Origin: origin);

            foreach (var record in Records)
                zone.AddZoneFileString(record, Origin: origin);

            nameServer  = new DNSServer(
                              new AuthoritativeDNSRequestHandler(zone),
                              new DNSServerOptions {
                                  EnableUDPUnicast    = false,
                                  EnableUDPMulticast  = false,
                                  EnableTCPUnicast    = true,
                                  TCPUnicastSocket    = new IPSocket(IPv4Address.Localhost, IPPort.Parse(0))
                              }
                          );

            await nameServer.Start();

            return nameServer.ActiveTCPUnicastSocket!.Value.Port;

        }

        #endregion

        #region (private) SetVariablesOfTheCSMS(params Entries)

        /// <summary>
        /// SetVariables of the DNS controllers, sent by the CSMS to the station
        /// over their connection, all of it or nothing (ACID): (null, variable,
        /// value) for DNSClientCtrlr, (id, ...) for a DNSServerCtrlr.
        /// </summary>
        private async Task<OCPPv2_1.SetVariableResult[]> SetVariablesOfTheCSMS(params (String? Server, String Variable, String Value)[] Entries)
        {

            var response = await csms!.OCPP.OUT.SetVariables(
                                     new OCPPv2_1.CSMS.SetVariablesRequest(
                                         Destination:           SourceRouting.To(NetworkingNode_Id.Parse("cs001")),
                                         VariableData:          [.. Entries.Select(entry => new OCPPv2_1.SetVariableData(
                                                                                                Component:       new OCPPv2_1.Component(Name:     entry.Server is null
                                                                                                                                                      ? protocols.OCPP.Node.DNSDeviceModel.ClientComponent
                                                                                                                                                      : protocols.OCPP.Node.DNSDeviceModel.ServerComponent,
                                                                                                                                        Instance: entry.Server),
                                                                                                Variable:        new OCPPv2_1.Variable(Name: entry.Variable),
                                                                                                AttributeValue:  entry.Value
                                                                                            ))],
                                         DataConsistencyModel:  OCPPv2_1.DataConsistencyModel.ACID
                                     )
                                 );

            Assert.That(response.Result.ResultCode, Is.EqualTo(ResultCode.OK), response.Result.ToString());

            return [.. response.SetVariableResults];

        }

        private static String Said(IEnumerable<OCPPv2_1.SetVariableResult> Results)

            => String.Join(" | ", Results.Select(result => $"{result.Component.Instance}.{result.Variable.Name}: {result.AttributeStatus} {result.AttributeStatusInfo?.ReasonCode} {result.AttributeStatusInfo?.AdditionalInfo}"));

        #endregion

        #region (private) TheCSMSGoesAway()

        /// <summary>
        /// The CSMS stops taking connections, and the station's connection to
        /// it is down.
        /// </summary>
        private async Task TheCSMSGoesAway()
        {

            await server!.Shutdown();

            Assert.That(await Within(() => !station!.OutboundConnections[connection].StartsWith("Connected", StringComparison.Ordinal)),
                        Is.True,
                        $"the connection is still up: {station!.OutboundConnections[connection]}");

        }

        #endregion

        #region (private static) Within(Condition) / Values(Answer) / Code(Answer)

        private static async Task<Boolean> Within(Func<Boolean> Condition)
        {

            var watch = Stopwatch.StartNew();

            while (!Condition())
            {

                if (watch.Elapsed > TimeSpan.FromSeconds(20))
                    return false;

                await Task.Delay(20);

            }

            return true;

        }

        private static String?[] Values(JObject Answer)
            => [.. (Answer["answers"] as JArray ?? []).Select(record => record["value"]?.Value<String>())];

        private static String Code(JObject Answer)
            => Answer["responseCode"]?.Value<String>() ?? Answer["refused"]?.ToString() ?? Answer.ToString();

        #endregion


        #region T1_T2_TheNamesOfTheZoneComeBackOverOCPP21()

        /// <summary>
        /// T1, T2: the station resolves a name of the CSMS's zone over its
        /// OCPP connection, both types of address, the answers in the order of
        /// the queries - and the CSMS was asked, never with more queries than
        /// a request carries. Over ws:// and over wss://.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task T1_T2_TheNamesOfTheZoneComeBackOverOCPP21(Boolean OverTLS)
        {

            CSMS21(OverTLS);
            await AStation("2.1");

            var answer = await station!.ResolveAsync("csms.station.internal", [ DNSResourceRecordTypes.A, DNSResourceRecordTypes.AAAA ]);

            Assert.Multiple(() => {
                Assert.That(Values(answer),  Is.EquivalentTo(new[] { "10.10.0.1", "2001:db8::1" }), answer.ToString());
                Assert.That(Requests(),      Is.Not.Empty,                                         "the CSMS was not asked");
                Assert.That(Requests(),      Is.All.InRange(1, 16),                                "a request carried no query or more than 16");
                Assert.That(station.DNSConfigurationJSON()["servers"]?.ToString() ?? "", Does.Contain("Accepted"));
            });

            // T17: no DNS message in the station's OCPP message log, which has
            // the others.
            var actions = station.OCPPMessages.Recent(1000).Select(entry => entry.Action).ToArray();

            Assert.Multiple(() => {
                Assert.That(actions, Does.Contain("BootNotification"), "the OCPP message log logs nothing");
                Assert.That(actions, Does.Not.Contain("ResolveDNS"),   "a DNS message is in the OCPP message log");
            });

        }

        #endregion

        #region T15_TheSameOverOCPP16AsDataTransfer()

        /// <summary>
        /// T15: the same over OCPP 1.6, as DataTransfer of the vendor
        /// "cloud.charging.open.dns". Over ws:// and over wss://.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task T15_TheSameOverOCPP16AsDataTransfer(Boolean OverTLS)
        {

            CentralSystem16(OverTLS);
            await AStation("1.6");

            var answer = await station!.ResolveAsync("csms.station.internal", [ DNSResourceRecordTypes.A ]);

            Assert.Multiple(() => {
                Assert.That(Values(answer),  Is.EqualTo(new[] { "10.10.0.1" }), answer.ToString());
                Assert.That(Requests(),      Is.Not.Empty,                      "the central system was not asked");
                Assert.That(station.OCPPMessages.Recent(1000).Select(entry => entry.Action), Does.Not.Contain("DataTransfer"),
                            "a DNS message is in the OCPP message log");
            });

        }

        #endregion

        #region T3_ANameOutsideTheGrantIsRefused()

        /// <summary>
        /// T3: a name outside what the station's rights profile allows is
        /// answered REFUSED, and one inside it is answered.
        /// </summary>
        [Test]
        public async Task T3_ANameOutsideTheGrantIsRefused()
        {

            limits = new ResolveDNSLimits(Names: [ "lc1.station.internal" ]);

            CSMS21();
            await AStation("2.1");

            var allowed  = await station!.ResolveAsync("lc1.station.internal",  [ DNSResourceRecordTypes.A ]);
            var refused  = await station. ResolveAsync("csms.station.internal", [ DNSResourceRecordTypes.A ]);

            Assert.Multiple(() => {
                Assert.That(Values(allowed),  Is.EqualTo(new[] { "10.10.0.2" }), allowed.ToString());
                Assert.That(Values(refused),  Is.Empty,                          refused.ToString());
                Assert.That(Code(refused),    Does.Contain("Refused").IgnoreCase, refused.ToString());
            });

            // T17: refused, logged with the identity and the name.
            String[] said;

            lock (logged)
                said = [.. logged];

            Assert.That(said.Any(line => line.Contains("cs001") && line.Contains("csms.station.internal")), Is.True,
                        "the refusal was not logged with the identity and the name: " + String.Join(" | ", said.TakeLast(10)));

        }

        #endregion

        #region T4_AResolverThatIsOffIsASecurityError()

        /// <summary>
        /// T4: where the CSMS resolves nothing for the station - its resolver
        /// off, as by default - the station is refused, and says so as the
        /// OCPPStatus of its name server; nothing is resolved.
        /// </summary>
        [Test]
        public async Task T4_AResolverThatIsOffIsASecurityError()
        {

            Assert.That(resolver!.TryUpdateDNSConfiguration(JObject.Parse("""{ "ocppResolver": { "enabled": false } }"""), out var error), Is.True, error);

            CSMS21();
            await AStation("2.1");

            var answer = await station!.ResolveAsync("csms.station.internal", [ DNSResourceRecordTypes.A ]);

            Assert.Multiple(() => {
                Assert.That(Values(answer),  Is.Empty, answer.ToString());
                Assert.That(Requests(),      Is.Not.Empty, "the CSMS was not asked");
                Assert.That(station.DNSConfigurationJSON()["servers"]?.ToString() ?? "", Does.Contain("Refused"));
            });

        }

        #endregion

        #region T9_ACSMSThatAsksTheStationIsRefused()

        /// <summary>
        /// T9: a ResolveDNS over the connection the station dialled - from its
        /// CSMS, downwards - is a SecurityError, whatever the station's own
        /// resolver says. Over ws:// and over wss://.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task T9_ACSMSThatAsksTheStationIsRefused(Boolean OverTLS)
        {

            CSMS21(OverTLS);
            await AStation("2.1");

            using var stream = new MemoryStream();
            DNSPacket.Query(DNSServiceName.Parse("csms.station.internal"), 4096, true, DNSResourceRecordTypes.A).Serialize(stream, false, []);
            var query    = stream.ToArray();

            var response = await csms!.OCPP.OUT.ResolveDNS(
                                     new OCPPv2_1.CS.ResolveDNSRequest(
                                         Destination:  SourceRouting.To(NetworkingNode_Id.Parse("cs001")),
                                         Queries:      [ query ]
                                     )
                                 );

            Assert.That(response.Result.ResultCode, Is.EqualTo(ResultCode.SecurityError), response.Result.ToString());

        }

        #endregion

        #region T11_InClearTextOnlyWithoutEncryptedOnly()

        /// <summary>
        /// T11: with "encryptedOnly", a name server over OCPP on a ws://
        /// connection is not asked.
        /// </summary>
        [Test]
        public async Task T11_InClearTextOnlyWithoutEncryptedOnly()
        {

            CSMS21();
            await AStation("2.1");

            Assert.That(station!.TryUpdateDNSConfiguration(JObject.Parse("""{ "encryptedOnly": true }"""), out var error), Is.True, error);

            var answer = await station.ResolveAsync("csms.station.internal", [ DNSResourceRecordTypes.A ]);

            Assert.Multiple(() => {
                Assert.That(Values(answer),  Is.Empty, answer.ToString());
                Assert.That(Requests(),      Is.Empty, "a name server over a connection in clear text was asked");
            });

        }

        #endregion

        #region T11_OverTLSAlsoWithEncryptedOnly()

        /// <summary>
        /// T11: with "encryptedOnly", a name server over OCPP on a wss://
        /// connection is asked.
        /// </summary>
        [Test]
        public async Task T11_OverTLSAlsoWithEncryptedOnly()
        {

            CSMS21(OverTLS: true);
            await AStation("2.1");

            Assert.That(station!.TryUpdateDNSConfiguration(JObject.Parse("""{ "encryptedOnly": true }"""), out var error), Is.True, error);

            var answer = await station.ResolveAsync("csms.station.internal", [ DNSResourceRecordTypes.A ]);

            Assert.Multiple(() => {
                Assert.That(Values(answer),  Is.EqualTo(new[] { "10.10.0.1" }), answer.ToString());
                Assert.That(Requests(),      Is.Not.Empty,                      "a name server over a connection over TLS was not asked");
            });

        }

        #endregion

        #region NothingIsAskedBeforeTheCSMSAcceptedTheStation()

        /// <summary>
        /// Until its CSMS accepted it, the station sends nothing of its own but
        /// its BootNotification: no ResolveDNS either.
        /// </summary>
        [Test]
        public async Task NothingIsAskedBeforeTheCSMSAcceptedTheStation()
        {

            CSMS21();
            await AStation("2.1", Boot: false);

            var answer = await station!.ResolveAsync("csms.station.internal", [ DNSResourceRecordTypes.A ]);

            Assert.Multiple(() => {
                Assert.That(Values(answer),  Is.Empty, answer.ToString());
                Assert.That(Requests(),      Is.Empty, "the station asked before its CSMS accepted it");
            });

        }

        #endregion


        #region T10_ANameServerOverItsOwnConnectionAloneIsCSMSUnreachable()

        /// <summary>
        /// T10: the station is connected to its CSMS by name, which its name
        /// server resolves - and which the resolver of the CSMS would answer
        /// as well, over the connection made by that name. A change from the CSMS after which the only name
        /// server would be one over that very connection is Rejected,
        /// CSMSUnreachable: after the next reconnect there would be no
        /// connection to resolve the name over. With the other name server
        /// beside it, the same change is taken. And a dry run with the server
        /// over OCPP alone - made outside a request of the CSMS, so that the
        /// connection can answer it - resolves another name of the zone over
        /// the connection, but not the name the connection is made by.
        /// </summary>
        [Test]
        public async Task T10_ANameServerOverItsOwnConnectionAloneIsCSMSUnreachable()
        {

            var port = await ANameServer("csms.station.internal. 300 IN A 127.0.0.1");

            CSMS21();
            await AStation("2.1",
                           DNS:   $$"""{ "servers": [ { "id": "plain", "address": "127.0.0.1", "port": {{port}}, "transport": "TCP", "queryTimeoutSeconds": 3 } ], "maxRetries": 0 }""",
                           Host:  "csms.station.internal");

            var cutOff  = await SetVariablesOfTheCSMS((null,   "Servers",    "csms"),
                                                      ("csms", "Address",    connection),
                                                      ("csms", "Transport",  "OCPP"));

            var servers = station!.DNSConfigurationJSON()["servers"]?.ToString() ?? "";

            var beside  = await SetVariablesOfTheCSMS((null,   "Servers",    "plain,csms"),
                                                      ("csms", "Address",    connection),
                                                      ("csms", "Transport",  "OCPP"));

            var dryRun  = await station.ResolveWithAsync(JObject.Parse($$"""{ "servers": [ { "id": "csms", "transport": "OCPP", "ocpp": { "connection": "{{connection}}" } } ] }"""),
                                                         [ "csms.station.internal", "lc1.station.internal" ],
                                                         TimeSpan.FromSeconds(10));

            Assert.Multiple(() => {

                Assert.That(cutOff.Select(result => result.AttributeStatus),                      Is.All.EqualTo(OCPPv2_1.SetVariableStatus.Rejected), Said(cutOff));
                Assert.That(cutOff.Select(result => result.AttributeStatusInfo?.ReasonCode),      Is.All.EqualTo("CSMSUnreachable"));
                Assert.That(cutOff[0].AttributeStatusInfo?.AdditionalInfo,                         Does.Contain("'csms.station.internal' would not resolve"));
                Assert.That(servers,                                                               Does.Not.Contain("\"OCPP\""), "the server over OCPP was stored although it was refused");

                Assert.That(beside.Select(result => result.AttributeStatus),                      Is.All.EqualTo(OCPPv2_1.SetVariableStatus.Accepted), Said(beside));
                Assert.That(station.DNSConfigurationJSON()["servers"]?.Select(server => server["id"]?.Value<String>()), Is.EqualTo(new[] { "plain", "csms" }));
                Assert.That(station.DNSConfigurationJSON()["servers"]?[1]?["transport"]?.Value<String>(),               Is.EqualTo("OCPP"));

                Assert.That(dryRun.Resolves("lc1.station.internal"),                               Is.True,  "the server over OCPP did not resolve another name over the connection");
                Assert.That(dryRun.Resolves("csms.station.internal"),                              Is.False, "the name of the connection resolved over that connection");

            });

        }

        #endregion

        #region ADryRunDuringARequestOfTheCSMSDoesNotAskOverItsConnection()

        /// <summary>
        /// Section 7.2: while the station answers a SetVariables of its CSMS,
        /// it reads nothing more from that connection until it has answered. So
        /// the dry run of the change does not ask a name server over that
        /// connection - which would only be waited for until the time of the
        /// dry run is up, ten seconds -, and the change is answered at once.
        /// </summary>
        /// <remarks>
        /// The station keeps resolving the names of all its connections, and
        /// its second one - never dialled - is made by a name that only the
        /// resolver of the CSMS knows. Once connected by name, the station has
        /// the name server over OCPP alone, which that name would be asked of.
        /// </remarks>
        [Test]
        public async Task ADryRunDuringARequestOfTheCSMSDoesNotAskOverItsConnection()
        {

            var port = await ANameServer("csms.station.internal. 300 IN A 127.0.0.1");

            CSMS21();
            await AStation("2.1",
                           DNS:   $$"""{ "servers": [ { "id": "plain", "address": "127.0.0.1", "port": {{port}}, "transport": "TCP", "queryTimeoutSeconds": 3 } ], "maxRetries": 0 }""",
                           Host:  "csms.station.internal");

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("A local controller, not dialled"), URL.Parse("ws://lc1.station.internal:1/cs001"), "CSMS", false, null, null,
                                                              out _, out var error, OCPPVersion: "2.1"),
                        Is.True, error);

            Assert.That(station.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                              { "servers": [ { "id": "csms", "transport": "OCPP", "ocpp": { "connection": "{{connection}}", "timeoutSeconds": 5 } } ],
                                                                "maxRetries": 0 }
                                                              """), out error),
                        Is.True, error);

            var asked    = Requests().Length;
            var watch    = Stopwatch.StartNew();

            var changed  = await SetVariablesOfTheCSMS((null, "MaxRetries", "1"));

            watch.Stop();

            Assert.Multiple(() => {
                Assert.That(changed.Select(result => result.AttributeStatus),  Is.All.EqualTo(OCPPv2_1.SetVariableStatus.Accepted), Said(changed));
                Assert.That(watch.Elapsed,                                      Is.LessThan(TimeSpan.FromSeconds(5)),               "the dry run waited for the connection of the request");
                Assert.That(Requests().Length,                                  Is.EqualTo(asked),                                  "the dry run asked over the connection of the request");
            });

        }

        #endregion

        #region ADeletionOfARootDuringARequestOfTheCSMSDoesNotAskOverItsConnection(Version)

        /// <summary>
        /// Section 7.2, as for a SetVariables: a DeleteCertificate of a root for
        /// the name servers makes a dry run as well - whether the names of the
        /// CSMS still resolve without it -, and while the station answers the
        /// request, it reads nothing more from that connection. So the dry run
        /// does not ask a name server over that connection, and the deletion is
        /// answered at once rather than after the ten seconds of the dry run.
        /// </summary>
        /// <remarks>
        /// As above, the never dialled second connection is made by a name that
        /// only the resolver of the CSMS knows, and the name server over OCPP is
        /// the only one. Nothing resolves without it, now as without the root,
        /// so the root goes.
        /// </remarks>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task ADeletionOfARootDuringARequestOfTheCSMSDoesNotAskOverItsConnection(String Version)
        {

            var port = await ANameServer("csms.station.internal. 300 IN A 127.0.0.1");

            if (Version == "2.1")
                CSMS21();
            else
                CentralSystem16();

            await AStation(Version,
                           DNS:   $$"""{ "servers": [ { "id": "plain", "address": "127.0.0.1", "port": {{port}}, "transport": "TCP", "queryTimeoutSeconds": 3 } ], "maxRetries": 0 }""",
                           Host:  "csms.station.internal");

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("A local controller, not dialled"), URL.Parse("ws://lc1.station.internal:1/cs001"), "CSMS", false, null, null,
                                                              out _, out var error, OCPPVersion: Version),
                        Is.True, error);

            Assert.That(station.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                              { "servers": [ { "id": "csms", "transport": "OCPP", "ocpp": { "connection": "{{connection}}", "timeoutSeconds": 5 } } ],
                                                                "maxRetries": 0 }
                                                              """), out error),
                        Is.True, error);

            using var rootKey  = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var rootRequest    = new CertificateRequest("CN=The name servers' CA", rootKey, HashAlgorithmName.SHA256);
            rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            using var root     = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));

            Assert.That(station.Certificates.Import(System.Text.Encoding.ASCII.GetBytes(root.ExportCertificatePem()),
                                                    CertificateKind.TLSRoot, null, "The name servers' CA", [ "dns" ], out _, out error),
                        Is.True, error);

            var hashes   = CertificateHashes.Of(root);
            var to       = SourceRouting.To(NetworkingNode_Id.Parse("cs001"));

            var asked    = Requests().Length;
            var watch    = Stopwatch.StartNew();

            var status   = Version == "2.1"
                               ? (await csms!.OCPP.OUT.DeleteCertificate(
                                            new OCPPv2_1.CSMS.DeleteCertificateRequest(
                                                to,
                                                new OCPPv2_1.CertificateHashData(OCPPv2_1.HashAlgorithm.SHA256, hashes.IssuerNameHash, hashes.IssuerKeyHash, hashes.SerialNumber)
                                            )
                                        )).Status.ToString()
                               : (await centralSystem!.OCPP.OUT.DeleteCertificate(
                                            new OCPPv1_6.CS.DeleteCertificateRequest(
                                                to,
                                                new OCPPv1_6.CertificateHashData(OCPPv1_6.HashAlgorithms.SHA256, hashes.IssuerNameHash, hashes.IssuerKeyHash, hashes.SerialNumber)
                                            )
                                        )).Status.ToString();

            watch.Stop();

            Assert.Multiple(() => {
                Assert.That(status,              Is.EqualTo("Accepted"));
                Assert.That(watch.Elapsed,       Is.LessThan(TimeSpan.FromSeconds(5)),  "the dry run waited for the connection of the request");
                Assert.That(Requests().Length,   Is.EqualTo(asked),                     "the dry run asked over the connection of the request");
                Assert.That(station.Certificates.Entries.Any(entry => entry.Thumbprint == CertificateEntry.ThumbprintOf(root)),
                                                 Is.False,                              "the root was not deleted");
            });

        }

        #endregion

        #region T13_WhileTheConnectionIsDownTheCacheAnswers_StaleAnswersIncluded()

        /// <summary>
        /// T13: while the connection is down, the station answers from its
        /// cache - an answer whose time to live is over included - and asks
        /// nobody over the connection.
        /// </summary>
        [Test]
        public async Task T13_WhileTheConnectionIsDownTheCacheAnswers_StaleAnswersIncluded()
        {

            Assert.That(resolver!.TryUpdateDNSConfiguration(JObject.Parse("""{ "ocppResolver": { "enabled": true, "zone": { "name": "station.internal", "records": [ "brief 1 IN A 10.10.0.9" ] } } }"""), out var error), Is.True, error);

            CSMS21();
            await AStation("2.1");

            var fresh   = await station!.ResolveAsync("brief.station.internal", [ DNSResourceRecordTypes.A ]);
            var asked   = Requests().Length;

            await TheCSMSGoesAway();

            // The time to live of one second is over.
            await Task.Delay(TimeSpan.FromSeconds(2));

            var stale   = await station.ResolveAsync("brief.station.internal", [ DNSResourceRecordTypes.A ]);

            Assert.Multiple(() => {
                Assert.That(Values(fresh),       Is.EqualTo(new[] { "10.10.0.9" }), fresh.ToString());
                Assert.That(asked,               Is.GreaterThan(0),                 "the CSMS was not asked while the connection was up");
                Assert.That(Values(stale),       Is.EqualTo(new[] { "10.10.0.9" }), "no stale answer while the connection is down: " + stale);
                Assert.That(Requests().Length,   Is.EqualTo(asked),                 "the CSMS was asked while the connection was down");
            });

        }

        #endregion

        #region T13_WhileTheConnectionIsDownTheOtherNameServersAreAsked()

        /// <summary>
        /// T13: while the connection is down, a name the cache does not have is
        /// asked of the station's other name servers.
        /// </summary>
        [Test]
        public async Task T13_WhileTheConnectionIsDownTheOtherNameServersAreAsked()
        {

            var port = await ANameServer("elsewhere.station.internal. 300 IN A 10.10.0.7");

            CSMS21();
            await AStation("2.1");

            Assert.That(station!.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                               { "servers": [ { "id": "csms",  "transport": "OCPP", "ocpp": { "connection": "{{connection}}", "timeoutSeconds": 5 } },
                                                                              { "id": "plain", "address": "127.0.0.1", "port": {{port}}, "transport": "TCP", "queryTimeoutSeconds": 3 } ],
                                                                 "queryTimeoutSeconds": 6, "maxRetries": 0 }
                                                               """), out var error),
                        Is.True, error);

            await TheCSMSGoesAway();

            var answer = await station.ResolveAsync("elsewhere.station.internal", [ DNSResourceRecordTypes.A ]);

            Assert.Multiple(() => {
                Assert.That(Values(answer),   Is.EqualTo(new[] { "10.10.0.7" }), answer.ToString());
                Assert.That(Requests(),       Is.Empty,                          "the CSMS was asked while the connection was down");
            });

        }

        #endregion


        #region (class) SshCSMS

        /// <summary>
        /// A CSMS over SSH: OCPP 2.1 on the subsystem "ocpp@open.charging.cloud",
        /// answering a BootNotification, a Heartbeat and - through the resolver
        /// of the test - a ResolveDNS; and, where it serves it, DNS-over-SSH on
        /// "dns@open.charging.cloud", from a zone with the same names.
        /// </summary>
        private sealed class SshCSMS : IAsyncDisposable
        {

            private readonly DNSServer  dns;

            public  ISshHostKey         HostKey     { get; } = SshHostKey.GenerateEd25519();
            public  SshServer           Server      { get; }
            public  SshMessageServer    Messages    { get; }

            /// <summary>The ResolveDNS requests that came over OCPP.</summary>
            public  ConcurrentQueue<JArray>  ResolveDNS  { get; } = new ();

            /// <summary>How many DNS queries came over DNS-over-SSH.</summary>
            public  Int32               OverSSH
                => overSSH;

            private Int32 overSSH;

            public String Fingerprint
                => SshFingerprint.Sha256(HostKey.PublicKeyBlob);

            public IPPort Port
                => Server.LocalEndPoint.Port;

            public SshCSMS(Func<String, IReadOnlyList<Byte[]>, Byte?, IReadOnlyList<String>, Task<ResolveDNSServed>>  Answer,
                           Boolean                                                                                    ServesDNS)
            {

                dns       = new DNSServer(
                                new AuthoritativeDNSRequestHandler(
                                    new InMemoryDNSZone().
                                        AddZoneFileString("station.internal. 300 IN SOA ns.station.internal. hostmaster.station.internal. 1 3600 600 86400 300", Origin: DomainName.Parse("station.internal.")).
                                        AddZoneFileString("csms.station.internal. 300 IN A 10.10.0.1",                                                          Origin: DomainName.Parse("station.internal."))
                                ),
                                new DNSServerOptions {
                                    EnableUDPUnicast    = false,
                                    EnableUDPMulticast  = false,
                                    EnableTCPUnicast    = false
                                }
                            );

                dns.OnDNSRequestReceived += (timestamp, server, serverType, request, cancellationToken) => {
                    Interlocked.Increment(ref overSSH);
                    return Task.CompletedTask;
                };

                Messages  = new SshMessageServer(new SshMessageServerOptions {
                                Subsystem     = "ocpp@open.charging.cloud",
                                Subprotocols  = [ "ocpp2.1" ]
                            });

                Messages.OnTextMessageReceived += async (timestamp, sender, connection, text, cancellationToken) => {

                    var message = JArray.Parse(text);

                    if (message[0].Value<Int32>() != 2)
                        return;

                    JArray answer;

                    switch (message[2].Value<String>())
                    {

                        case "BootNotification":
                            answer = new JArray(3, message[1], new JObject(
                                                                   new JProperty("status",       "Accepted"),
                                                                   new JProperty("currentTime",  DateTimeOffset.UtcNow.ToString("o")),
                                                                   new JProperty("interval",     300)
                                                               ));
                            break;

                        case "Heartbeat":
                            answer = new JArray(3, message[1], new JObject(new JProperty("currentTime", DateTimeOffset.UtcNow.ToString("o"))));
                            break;

                        case "ResolveDNS":

                            ResolveDNS.Enqueue(message);

                            if (!ResolveDNSWire.TryParseRequestData(message[3], out var queries, out var timeout, out var via, out var problem))
                            {
                                answer = new JArray(4, message[1], "FormationViolation", problem, new JObject());
                                break;
                            }

                            var served = await Answer("cs001", queries, timeout, via);

                            answer = served.Answers is not null
                                         ? new JArray(3, message[1], ResolveDNSWire.ResponseData(served.Answers))
                                         : new JArray(4, message[1], "SecurityError", served.Refusal ?? "", new JObject());
                            break;

                        default:
                            answer = new JArray(3, message[1], new JObject());
                            break;

                    }

                    await connection.SendTextMessage(answer.ToString(Formatting.None), cancellationToken);

                };

                Server    = new SshServer(new SshServerOptions {
                                HostKeys       = [ HostKey ],
                                Authenticator  = new SshUserAuthenticator((request, cancellationToken) => ValueTask.FromResult(true)),
                                Subsystems     = (session, name, cancellationToken) => ValueTask.FromResult<SshSubsystemHandler?>(
                                                     name == Messages.Subsystem
                                                         ? Messages.Handler
                                                         : name == DNSServer.SSHSubsystemName && ServesDNS
                                                               ? async (context, token) => {
                                                                     try   { await dns.ServeSSHSubsystemAsync(context, token); }
                                                                     catch (OperationCanceledException) { }
                                                                 }
                                                               : null
                                                 )
                            });

            }

            public Task Start()
                => Server.StartAsync(new IPSocket(IPv4Address.Localhost, IPPort.Auto), CancellationToken.None).AsTask();

            public async ValueTask DisposeAsync()
            {
                await Server.DisposeAsync();
                await dns.Stop();
            }

        }

        #endregion

        #region (private) AStationOverSSH(ServesDNS, EncryptedOnly)

        /// <summary>
        /// The station, connected over ssh:// to a CSMS whose host key it is
        /// pinned to - no probation -, asking it as its only name server, and
        /// accepted by it.
        /// </summary>
        private async Task AStationOverSSH(Boolean  ServesDNS,
                                           Boolean  EncryptedOnly,
                                           Boolean  OnProbation   = false)
        {

            sshCSMS = new SshCSMS(Answer, ServesDNS);
            await sshCSMS.Start();

            station = TestStations.New(Path.Combine(directory, "station"), TestStations.Offline, WithDisplay: false);

            // Pinned, or believed on first use and then on probation for an hour.
            Assert.That(OnProbation
                            ? station.Connections.TryAddConnection(I18NString.Create("The CSMS over SSH"), URL.Parse($"ssh://cs001@127.0.0.1:{sshCSMS.Port}"), "CSMS", true, null, null,
                                                                   out var id, out var error, SshTrust: new cloud.charging.open.protocols.WWCP.Node.Connections.SshTrustSettings("HostKey", null, 3600))
                            : station.Connections.TryAddConnection(I18NString.Create("The CSMS over SSH"), URL.Parse($"ssh://cs001@127.0.0.1:{sshCSMS.Port}"), "CSMS", true, null, null,
                                                                   out id, out error, SshHostKey: sshCSMS.Fingerprint),
                        Is.True, error);

            connection = id!;

            Assert.That(station.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                              { "servers": [ { "id": "csms", "transport": "OCPP", "ocpp": { "connection": "{{connection}}", "timeoutSeconds": 5 } } ],
                                                                "queryTimeoutSeconds": 6, "maxRetries": 0, "encryptedOnly": {{(EncryptedOnly ? "true" : "false")}} }
                                                              """), out error),
                        Is.True, error);

            var started = station = await TestStations.Booted(station, Path.Combine(directory, "station"));

            Assert.That(await Within(() => started.OutboundConnections[connection].StartsWith("Connected", StringComparison.Ordinal) &&
                                           (OnProbation || started.RegistrationJSON()["2.1"]?["state"]?.Value<String>() == "Accepted")),
                        Is.True,
                        $"the station did not get connected over SSH{(OnProbation ? "" : " and accepted")}: {started.OutboundConnections[connection]}, {started.RegistrationJSON()}");

        }

        #endregion


        #region OverSSH_TheChannelOfDNSOverSSHIsPreferred()

        /// <summary>
        /// Section 6.2 and decision Q9: over ssh://, the station asks over a
        /// channel of DNS-over-SSH of that connection, and sends no ResolveDNS.
        /// </summary>
        [Test]
        public async Task OverSSH_TheChannelOfDNSOverSSHIsPreferred()
        {

            await AStationOverSSH(ServesDNS: true, EncryptedOnly: false);

            var answer = await station!.ResolveAsync("csms.station.internal", [ DNSResourceRecordTypes.A ]);

            Assert.Multiple(() => {
                Assert.That(Values(answer),               Is.EqualTo(new[] { "10.10.0.1" }), answer.ToString());
                Assert.That(sshCSMS!.OverSSH,             Is.GreaterThan(0),                 "nothing was asked over DNS-over-SSH");
                Assert.That(sshCSMS.ResolveDNS.Count,     Is.Zero,                           "a ResolveDNS was sent although the connection serves DNS-over-SSH");
            });

        }

        #endregion

        #region OverSSH_WithoutDNSOverSSHItIsAskedOverOCPP_AndEncryptedOnlyLetsIt()

        /// <summary>
        /// Where the far end of the ssh:// connection refuses DNS-over-SSH, the
        /// station asks over OCPP - also with "encryptedOnly", an SSH connection
        /// being encrypted (T11).
        /// </summary>
        [Test]
        public async Task OverSSH_WithoutDNSOverSSHItIsAskedOverOCPP_AndEncryptedOnlyLetsIt()
        {

            await AStationOverSSH(ServesDNS: false, EncryptedOnly: true);

            var answer = await station!.ResolveAsync("csms.station.internal", [ DNSResourceRecordTypes.A ]);

            Assert.Multiple(() => {
                Assert.That(Values(answer),               Is.EqualTo(new[] { "10.10.0.1" }), answer.ToString());
                Assert.That(sshCSMS!.OverSSH,             Is.Zero,                           "DNS-over-SSH was served although it is refused");
                Assert.That(sshCSMS.ResolveDNS.Count,     Is.GreaterThan(0),                 "no ResolveDNS was sent");
            });

        }

        #endregion


        #region T12_NothingIsAskedWhileTheConnectionIsOnProbation()

        /// <summary>
        /// T12: while the key of the connection is on probation - a host key
        /// believed on first use -, the station asks over it neither
        /// DNS-over-SSH nor ResolveDNS, and says why.
        /// </summary>
        [Test]
        public async Task T12_NothingIsAskedWhileTheConnectionIsOnProbation()
        {

            await AStationOverSSH(ServesDNS: true, EncryptedOnly: false, OnProbation: true);

            var answer = await station!.ResolveAsync("csms.station.internal", [ DNSResourceRecordTypes.A ]);

            Assert.Multiple(() => {
                Assert.That(Values(answer),               Is.Empty, answer.ToString());
                Assert.That(sshCSMS!.OverSSH,             Is.Zero,  "DNS-over-SSH was asked over a connection on probation");
                Assert.That(sshCSMS.ResolveDNS.Count,     Is.Zero,  "a ResolveDNS was sent over a connection on probation");
                Assert.That(station.DNSConfigurationJSON()["servers"]?.ToString() ?? "", Does.Contain("OnProbation"));
            });

        }

        #endregion

    }

}
