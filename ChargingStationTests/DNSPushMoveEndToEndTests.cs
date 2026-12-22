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

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.Mail;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Server;
using org.GraphDefined.Vanaheimr.Hermod.WebSocket;

using cloud.charging.open.protocols.OCPP.WebSockets;
using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.WWCP.Node.KeyPins;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A connection that follows a pushed change of its name (white paper "DNS Push in
    /// Operation", sections 3.3 and 3.4; test criteria O1 to O8): the station dials its
    /// CSMS by a name with two addresses - two nodes of the CSMS, on 127.0.0.1 and
    /// 127.0.0.2 -, subscribes to that name at its name server over SSH, and the address
    /// it is connected to is removed from the zone.
    /// </summary>
    /// <remarks>
    /// The two nodes share no registry of connections (O9): each takes the station at once.
    /// </remarks>
    [TestFixture]
    [NonParallelizable]
    public partial class DNSPushMoveEndToEndTests
    {

        #region Data

        private static readonly ISshHostKey     hostKey      = SshHostKey.GenerateEd25519();
        private static readonly ISshHostKey     stationKey   = SshHostKey.GenerateEd25519();
        private static readonly String          print        = SshFingerprint.Sha256(hostKey.PublicKeyBlob);
        private static readonly DNSServiceName  CSMSName     = DNSServiceName.Parse("csms.example.org.");

        private const String                    Nowhere      = "127.0.0.3";

        private String                                        directory    = "";
        private ChargingStation?                              station;
        private readonly List<OCPPv2_1.CSMS.TestCSMSNode>     csmsNodes    = [];
        private readonly List<OCPPWebSocketServer>            servers      = [];
        private readonly List<IAsyncDisposable>               disposing    = [];
        private InMemoryDNSZone?                              zone;
        private IPPort                                        nameServerPort;
        private IPPort                                        csmsPort;
        private String                                        connection   = "";

        /// <summary>
        /// The BootNotifications the CSMS nodes were sent, and the security events of the
        /// station's connection: type, then techInfo.
        /// </summary>
        private Int32                                         boots;
        private readonly ConcurrentQueue<(String Type, String TechInfo)>  events  = new ();

        /// <summary>
        /// The types of the SecurityEventNotifications the CSMS nodes were sent.
        /// </summary>
        private readonly ConcurrentQueue<String>                          toldTheCSMS  = new ();

        /// <summary>
        /// The servers of the nodes that answer every upgrade 409.
        /// </summary>
        private readonly ConcurrentBag<OCPPWebSocketServer>               refusing  = [];

        // One node of the CSMS over wss://, on both addresses of its name (continuity token).
        private static readonly ECDsa                                     tlsKey    = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private X509Certificate2?                                         tlsCertificate;
        private OCPPWebSocketServer?                                      tlsServer;
        private IPPort                                                    tlsPort;
        private readonly ConcurrentQueue<WebSocketDuplicateConnection>    tlsDuplicates  = new ();

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task ANameServerAndTwoNodesOfTheCSMS()
        {

            directory = TestStations.TemporaryDirectory("dns-push-move");
            boots     = 0;
            events.Clear();
            toldTheCSMS.Clear();
            refusing.Clear();

            (zone, nameServerPort) = await NameServer();

            // Two nodes of one CSMS, on one port of two addresses.
            CSMSNode("csmsA", IPv4Address.Parse("127.0.0.1"));
            CSMSNode("csmsB", IPv4Address.Parse("127.0.0.2"));

        }

        [OneTimeTearDown]
        public void DisposeTheKey()
        {
            tlsKey.Dispose();
        }

        [TearDown]
        public async Task TakeThemAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            foreach (var server in servers)
                await server.Shutdown();

            foreach (var node in csmsNodes)
                await node.Stop();

            foreach (var server in servers)
                await server.DisposeAsync();

            foreach (var disposable in Enumerable.Reverse(disposing))
            {
                try { await disposable.DisposeAsync(); } catch (Exception) { }
            }

            station = null;

            // What the TLS node announced of HTTP/3 for its port is not to send a later test's client,
            // which may get the same port, over HTTP/3.
            if (tlsServer is not null)
                WebSocketAlternativeServices.Forget(URL.Parse(TLSEndpoint));

            tlsServer = null;
            tlsCertificate?.Dispose();
            tlsCertificate = null;
            tlsDuplicates.Clear();
            csmsNodes.Clear();
            servers.  Clear();
            disposing.Clear();

            TestStations.Remove(directory);

        }

        #endregion


        #region (private) NameServer()

        /// <summary>
        /// A name server of "example.org" behind an SSH server, with DNS Push, which lets
        /// the station's key in: csms.example.org at both nodes of the CSMS.
        /// </summary>
        private async Task<(InMemoryDNSZone Zone, IPPort Port)> NameServer()
        {

            var zone = new InMemoryDNSZone().
                           Add(new SOA(
                                   DomainName.        Parse("example.org."),
                                   DNSQueryClasses.IN,
                                   TimeSpan.          FromSeconds(300),
                                   DomainName.        Parse("ns.example.org."),
                                   SimpleEMailAddress.Parse("hostmaster@example.org"),
                                   1,
                                   TimeSpan.          FromSeconds(3600),
                                   TimeSpan.          FromSeconds(600),
                                   TimeSpan.          FromSeconds(86400),
                                   TimeSpan.          FromSeconds(300)
                               )).
                           Add(A("127.0.0.1"), A("127.0.0.2"));

            var dns  = new DNSServer(new AuthoritativeDNSRequestHandler(zone),
                                     new DNSServerOptions {
                                         EnableUDPUnicast    = false,
                                         EnableUDPMulticast  = false,
                                         EnableTCPUnicast    = false,
                                         EnableDNSPush       = true
                                     });

            var ssh  = new SshServer(new SshServerOptions {
                           HostKeys       = [ hostKey ],
                           Authenticator  = SshUserAuthenticator.ForAuthorizedKeys(stationKey.PublicKeyBlob),
                           Subsystems     = (session, name, ct) => ValueTask.FromResult<SshSubsystemHandler?>(
                                                name == DNSServer.SSHSubsystemName
                                                    ? dns.ServeSSHSubsystemAsync
                                                    : null
                                            )
                       });

            await ssh.StartAsync(new IPSocket(IPv4Address.Localhost, IPPort.Auto));

            disposing.Add(ssh);

            return (zone, ssh.LocalEndPoint.Port);

        }

        private static A A(String Address)
            => new (CSMSName, DNSQueryClasses.IN, TimeSpan.FromSeconds(300), IPv4Address.Parse(Address));

        #endregion

        #region (private) CSMSNode(Id, Address)

        /// <summary>
        /// A node of the CSMS on the given address - on the port of the first one -, which
        /// counts the BootNotifications it is sent.
        /// </summary>
        private void CSMSNode(String Id, IPv4Address Address)
        {

            var node    = new OCPPv2_1.CSMS.TestCSMSNode(
                              Id:                NetworkingNode_Id.Parse(Id),
                              VendorName:        "GraphDefined",
                              Model:             "A node of a CSMS",
                              HTTPAPI_Disabled:  true
                          );

            var server  = node.AttachWebSocketServer(
                              IPAddress:              Address,
                              TCPPort:                servers.Count > 0 ? csmsPort : null,
                              RequireAuthentication:  false,
                              DisableWebSocketPings:  true,
                              AutoStart:              true
                          );

            node.OCPP.IN.OnBootNotificationRequestReceived += (timestamp, sender, connection, request, cancellationToken) => {
                Interlocked.Increment(ref boots);
                return Task.CompletedTask;
            };

            node.OCPP.IN.OnSecurityEventNotificationRequestReceived += (timestamp, sender, connection, request, cancellationToken) => {
                toldTheCSMS.Enqueue(request.Type.ToString());
                return Task.CompletedTask;
            };

            if (servers.Count == 0)
                csmsPort = server.IPPort;

            csmsNodes.Add(node);
            servers.  Add(server);

        }

        #endregion

        #region (private) TLSNode()

        /// <summary>
        /// A node of the CSMS over wss://, on every address - both of its name -, judging a second connection
        /// of an identity as it does by default (Probe): one server, wherever the station dials it.
        /// </summary>
        private OCPPWebSocketServer TLSNode()
        {

            var request = new CertificateRequest("CN=csms.example.org", tlsKey, HashAlgorithmName.SHA256);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.1") ], false));

            using (var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)))
                tlsCertificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx, "x"), "x", X509KeyStorageFlags.UserKeySet);

            var node    = new OCPPv2_1.CSMS.TestCSMSNode(
                              Id:                NetworkingNode_Id.Parse("csmsT"),
                              VendorName:        "GraphDefined",
                              Model:             "A node of a CSMS over TLS",
                              HTTPAPI_Disabled:  true
                          );

            var server  = node.AttachWebSocketServer(
                              IPAddress:                  IPv4Address.Any,
                              RequireAuthentication:      false,
                              DisableWebSocketPings:      true,
                              ServerCertificateSelector:  (tcpServer, tcpClient) => tlsCertificate!,
                              AutoStart:                  true
                          );

            server.OnDuplicateConnection += (timestamp, sender, duplicate, cancellationToken) => {
                tlsDuplicates.Enqueue(duplicate);
                return Task.CompletedTask;
            };

            node.OCPP.IN.OnBootNotificationRequestReceived += (timestamp, sender, connection, request, cancellationToken) => {
                Interlocked.Increment(ref boots);
                return Task.CompletedTask;
            };

            tlsPort   = server.IPPort;
            tlsServer = server;

            csmsNodes.Add(node);
            servers.  Add(server);

            return server;

        }

        #endregion

        #region (private) AStation(DNSChanges, OverTLS = false, NameServer = null)

        /// <summary>
        /// The station, connected by the name of the CSMS to one of its nodes and accepted
        /// there, subscribed to that name at the name server over SSH - or at the one whose
        /// entry of "dns.servers" is given, made for the station -; its peer follows DNS
        /// changes as given.
        /// </summary>
        private async Task AStation(DNSChangeSettings               DNSChanges,
                                    Boolean                         OverTLS      = false,
                                    Func<ChargingStation, String>?  NameServer   = null)
        {

            var at = Path.Combine(directory, "station");

            Directory.CreateDirectory(Path.Combine(at, WWCPNode.DefaultSSHDirectory));

            await SshKeyGenerator.WriteKeyPairAsync(stationKey, Path.Combine(at, WWCPNode.DefaultSSHDirectory, WWCPNode.DNSSSHClientKeyFileName));

            station = TestStations.New(at, TestStations.Offline, WithDisplay: false);

            var nameServer = NameServer?.Invoke(station) ??
                             $$"""
                             { "address": "127.0.0.1", "port": {{nameServerPort}}, "transport": "SSH", "push": true,
                               "ssh": { "hostKeyPins": [ "{{print}}" ] } }
                             """;

            Assert.That(station.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                              { "servers": [ {{nameServer}} ],
                                                                "queryTimeoutSeconds": 5, "maxRetries": 0 }
                                                              """), out var error),
                        Is.True, error);

            Assert.That(OverTLS
                            ? station.Connections.TryAddConnection(I18NString.Create("The CSMS, by its name"), URL.Parse(TLSEndpoint), "CSMS", true, null, null,
                                                                   out var id, out error, OCPPVersion: "2.1", ServerKeyPins: KeyPin.FromKey(tlsKey).ToHex())
                            : station.Connections.TryAddConnection(I18NString.Create("The CSMS, by its name"), URL.Parse($"ws://csms.example.org:{csmsPort}/cs001"), "CSMS", true, null, null,
                                                                   out id, out error, OCPPVersion: "2.1"),
                        Is.True, error);

            connection = id!;

            Assert.That(station.Connections.TrySetDNSChanges(station.Connections.PeerOf(connection)!.Id, DNSChanges, out error), Is.True, error);

            var started = station = await TestStations.Booted(station, at);

            started.OnDNSChangeEvent += (connection, type, techInfo) => events.Enqueue((type, techInfo));

            Assert.That(await Within(() => started.OutboundConnections[connection].StartsWith("Connected", StringComparison.Ordinal) &&
                                           started.RegistrationJSON()["2.1"]?["state"]?.Value<String>() == "Accepted" &&
                                           started.DNSSubscribedNames.Any(name => name.ToString() == "csms.example.org/A") &&
                                           started.DNSPushStatusOf(started.DNSServers[0]) == DNSPushStatus.Subscribed &&
                                           ConnectedTo() is not null),
                        Is.True,
                        $"the station did not get connected, accepted and subscribed: {started.OutboundConnections[connection]}, {started.RegistrationJSON()}, " +
                        $"{started.DNSConfigurationJSON()}");

        }

        #endregion

        #region (private) TLSEndpoint / TokenKept()

        private String TLSEndpoint
            => $"wss://csms.example.org:{tlsPort}/cs001";

        /// <summary>
        /// The continuity token the station keeps on disk for the endpoint of its connection over wss://.
        /// </summary>
        private String? TokenKept()
        {

            var file = Path.Combine(station!.Connections.Path, ContinuityTokenStore.FileName);

            return File.Exists(file)
                       ? JObject.Parse(File.ReadAllText(file))[URL.Parse(TLSEndpoint).ToString()]?.Value<String>()
                       : null;

        }

        #endregion

        #region (private) ConnectedTo() / Status() / EventsOf(Type)

        /// <summary>
        /// The address the station's connection runs to, as it says it was dialled through.
        /// </summary>
        private String? ConnectedTo()
        {

            var through = station!.DNSChangeStatusOf(connection)?.DialledThrough?.Split(", ");

            return through is { Length: 2 } ? through[1] : null;

        }

        private DNSChangeStatus Status()
            => station!.DNSChangeStatusOf(connection)!;

        private String[] EventsOf(String Type)
            => [.. events.Where(@event => @event.Type == Type).Select(@event => @event.TechInfo)];

        private static String Other(String Address)
            => Address == "127.0.0.1" ? "127.0.0.2" : "127.0.0.1";

        #endregion

        #region (private static) Within(Condition, Seconds = 20)

        private static async Task<Boolean> Within(Func<Boolean> Condition, Int32 Seconds = 20)
        {

            var watch = Stopwatch.StartNew();

            while (!Condition())
            {

                if (watch.Elapsed > TimeSpan.FromSeconds(Seconds))
                    return false;

                await Task.Delay(50);

            }

            return true;

        }

        #endregion


        #region O1_TheAddressItIsConnectedTo_IsRemoved_ItMovesMakeBeforeBreak()

        /// <summary>
        /// O1: the address the connection runs to is removed from the name; MoveOnRemoval,
        /// spread 0. The station dials the other node, is taken there, closes the old
        /// connection, and says DNSPushMovedTarget - without a second BootNotification: a
        /// move is not a restart. Its subscription goes on over the name server.
        /// </summary>
        [Test]
        public async Task O1_TheAddressItIsConnectedTo_IsRemoved_ItMovesMakeBeforeBreak()
        {

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, null));

            var from  = ConnectedTo()!;
            var to    = Other(from);

            Assert.That(Status().Current, Is.True);
            Assert.That(boots,            Is.EqualTo(1));

            zone!.Set(A(to));

            Assert.That(await Within(() => EventsOf("DNSPushMovedTarget").Length == 1 && ConnectedTo() == to),
                        Is.True, $"it did not move: at {ConnectedTo()}, events {String.Join("; ", events)}, {station!.OutboundConnections[connection]}");

            Assert.That(await Within(() => station!.OutboundConnections[connection].StartsWith("Connected", StringComparison.Ordinal)),
                        Is.True, station!.OutboundConnections[connection]);

            Assert.Multiple(() => {
                Assert.That(EventsOf("DNSPushMovedTarget")[0],                       Is.EqualTo($"csms.example.org: {from} -> {to}; {from} was removed"));
                Assert.That(Status().Current,                                       Is.True);
                Assert.That(Status().MovesInTheLastHour,                            Is.EqualTo(1));
                Assert.That(boots,                                                  Is.EqualTo(1), "a move is not a restart");
                Assert.That(station!.RegistrationJSON()["2.1"]?["state"]?.Value<String>(),  Is.EqualTo("Accepted"));
                Assert.That(EventsOf("DNSChangeMoveFailed"),                        Is.Empty);
                Assert.That(station.DNSPushStatusOf(station.DNSServers[0]),         Is.EqualTo(DNSPushStatus.Subscribed));
            });

        }

        #endregion

        #region O2_TheOtherAddressCannotBeReached_ItStays_AndSaysSoOnce()

        /// <summary>
        /// O2: what is left of the name cannot be reached. No move: the old connection
        /// stays, and DNSChangeMoveFailed is said once.
        /// </summary>
        [Test]
        public async Task O2_TheOtherAddressCannotBeReached_ItStays_AndSaysSoOnce()
        {

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, null));

            var from = ConnectedTo()!;

            zone!.Set(A(Nowhere));

            Assert.That(await Within(() => EventsOf("DNSChangeMoveFailed").Length == 1),
                        Is.True, $"no DNSChangeMoveFailed: events {String.Join("; ", events)}");

            Assert.Multiple(() => {
                Assert.That(EventsOf("DNSChangeMoveFailed")[0],  Does.StartWith($"csms.example.org: {Nowhere} "));
                Assert.That(ConnectedTo(),                       Is.EqualTo(from));
                Assert.That(Status().Current,                    Is.False, "a change concerns it");
                Assert.That(station!.OutboundConnections[connection],  Does.StartWith("Connected"));
                Assert.That(EventsOf("DNSPushMovedTarget"),      Is.Empty);
                Assert.That(boots,                               Is.EqualTo(1));
            });

        }

        #endregion

        #region O2b_TheOtherNodeAnswers409_ItStays_AndSaysWhy()

        /// <summary>
        /// O2, with a node that is reached and refuses: the other node of the CSMS answers
        /// the upgrade 409 - another connection of this identity is alive there. No move:
        /// the old connection stays, and DNSChangeMoveFailed says the 409.
        /// </summary>
        [Test]
        public async Task O2b_TheOtherNodeAnswers409_ItStays_AndSaysWhy()
        {

            foreach (var server in servers)
                server.OnValidateWebSocketConnection += (timestamp, endpoint, webSocket, eventTrackingId, cancellationToken) =>
                    Task.FromResult<HTTPResponse?>(
                        refusing.Contains(server) && webSocket.HTTPRequest is HTTPRequest request
                            ? new HTTPResponse.Builder(request) {
                                  HTTPStatusCode  = HTTPStatusCode.Conflict,
                                  Connection      = org.GraphDefined.Vanaheimr.Hermod.HTTP.ConnectionType.Close,
                                  RetryAfter      = "30",
                                  ContentType     = HTTPContentType.Text.PLAIN,
                                  Content         = "Another connection of this identity is alive.".ToUTF8Bytes()
                              }.AsImmutable
                            : null
                    );

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, null));

            var from  = ConnectedTo()!;
            var to    = Other(from);

            refusing.Add(servers[to == "127.0.0.1" ? 0 : 1]);

            zone!.Set(A(to));

            Assert.That(await Within(() => EventsOf("DNSChangeMoveFailed").Length == 1),
                        Is.True, $"no DNSChangeMoveFailed: events {String.Join("; ", events)}");

            Assert.Multiple(() => {
                Assert.That(EventsOf("DNSChangeMoveFailed")[0],  Does.Contain("409"));
                Assert.That(EventsOf("DNSChangeMoveFailed")[0],  Does.Contain($"the connection stays at {from}"));
                Assert.That(ConnectedTo(),                       Is.EqualTo(from));
                Assert.That(station!.OutboundConnections[connection],  Does.StartWith("Connected"));
                Assert.That(EventsOf("DNSPushMovedTarget"),      Is.Empty);
                Assert.That(boots,                               Is.EqualTo(1));
            });

        }

        #endregion

        #region O3_EveryAddressIsRemoved_ItStays_AndSaysSoOnce()

        /// <summary>
        /// O3: every address of the name is removed. The connection stays; DNSChangeNoTarget
        /// once.
        /// </summary>
        [Test]
        public async Task O3_EveryAddressIsRemoved_ItStays_AndSaysSoOnce()
        {

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, null));

            var from = ConnectedTo()!;

            zone!.Remove(CSMSName, DNSResourceRecordTypes.A);

            Assert.That(await Within(() => EventsOf("DNSChangeNoTarget").Length == 1),
                        Is.True, $"no DNSChangeNoTarget: events {String.Join("; ", events)}");

            // Nothing more comes of it.
            await Task.Delay(1000);

            Assert.Multiple(() => {
                Assert.That(EventsOf("DNSChangeNoTarget"),        Has.Length.EqualTo(1));
                Assert.That(ConnectedTo(),                        Is.EqualTo(from));
                Assert.That(Status().Current,                     Is.False);
                Assert.That(station!.OutboundConnections[connection],  Does.StartWith("Connected"));
                Assert.That(EventsOf("DNSPushMovedTarget"),       Is.Empty);
                Assert.That(EventsOf("DNSChangeMoveFailed"),      Is.Empty);
            });

        }

        #endregion

        #region O15_AValidatedZone_WithoutASetClock_MovesNothing_AndTheCSMSIsToldDNSChangeBogus()

        /// <summary>
        /// O14/O15 ("DNS Push in Operation", sections 4.3 and 4.4): example.org is a zone the
        /// station validates, and no time server has set its clock - no signature can be
        /// judged. A push removes the address it is connected to: it does not move, says
        /// DNSChangeBogus once, and the CSMS is told it as a security event.
        /// </summary>
        [Test]
        public async Task O15_AValidatedZone_WithoutASetClock_MovesNothing_AndTheCSMSIsToldDNSChangeBogus()
        {

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, null));

            Assert.That(station!.TryUpdateDNSConfiguration(JObject.Parse("""{ "dnssec": { "validateZones": [ "example.org" ] } }"""), out var error),
                        Is.True, error);

            Assert.That(station.DNSSECStatus,                                         Is.EqualTo(DNSSECStatuses.NoTime));

            var from = ConnectedTo()!;

            zone!.Set(A(Other(from)));

            Assert.That(await Within(() => EventsOf("DNSChangeBogus").Length == 1 && toldTheCSMS.Contains("DNSChangeBogus")),
                        Is.True, $"no DNSChangeBogus: events {String.Join("; ", events)}, the CSMS told {String.Join(", ", toldTheCSMS)}");

            // Given the time a move would take.
            await Task.Delay(1000);

            Assert.Multiple(() => {
                Assert.That(EventsOf("DNSChangeBogus")[0],                            Does.StartWith("csms.example.org: Indeterminate"));
                Assert.That(ConnectedTo(),                                            Is.EqualTo(from), "it moved");
                Assert.That(EventsOf("DNSPushMovedTarget"),                           Is.Empty);
                Assert.That(station.OutboundConnections[connection],                  Does.StartWith("Connected"));
                Assert.That(station.DNSConfigurationJSON().Value<String>("dnssecStatus"), Is.EqualTo("NoTime"));
                Assert.That(boots,                                                    Is.EqualTo(1));
            });

        }

        #endregion

        #region O6_MovesBeyondTheBudget_AreTakenAtTheNextDial()

        /// <summary>
        /// O6: one move within the hour at most. The first removal moves; the second does
        /// not, and DNSChangeMoveBudget is said once.
        /// </summary>
        [Test]
        public async Task O6_MovesBeyondTheBudget_AreTakenAtTheNextDial()
        {

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, 1));

            var from  = ConnectedTo()!;
            var to    = Other(from);

            zone!.Set(A(to));

            Assert.That(await Within(() => EventsOf("DNSPushMovedTarget").Length == 1 && ConnectedTo() == to),
                        Is.True, $"it did not move: at {ConnectedTo()}, events {String.Join("; ", events)}");

            zone.Set(A(from));

            Assert.That(await Within(() => EventsOf("DNSChangeMoveBudget").Length == 1),
                        Is.True, $"no DNSChangeMoveBudget: events {String.Join("; ", events)}");

            await Task.Delay(1000);

            Assert.Multiple(() => {
                Assert.That(ConnectedTo(),                        Is.EqualTo(to), "it stays");
                Assert.That(Status().Current,                     Is.False);
                Assert.That(EventsOf("DNSPushMovedTarget"),       Has.Length.EqualTo(1));
                Assert.That(EventsOf("DNSChangeMoveBudget"),      Has.Length.EqualTo(1));
            });

        }

        #endregion

        #region O7_Ignore_LeavesItAlone()

        /// <summary>
        /// O7: Ignore; the address it is connected to is removed. Nothing happens to the
        /// connection: it says that a change concerns it, and moves nowhere.
        /// </summary>
        [Test]
        public async Task O7_Ignore_LeavesItAlone()
        {

            await AStation(new DNSChangeSettings(OnDNSChange.Ignore, 0, null, null));

            var from = ConnectedTo()!;

            zone!.Set(A(Other(from)));

            Assert.That(await Within(() => !Status().Current),
                        Is.True, "the change was not seen");

            await Task.Delay(1000);

            Assert.Multiple(() => {
                Assert.That(ConnectedTo(),     Is.EqualTo(from));
                Assert.That(events,            Is.Empty);
                Assert.That(Status().Mode,     Is.EqualTo(OnDNSChange.Ignore));
                Assert.That(station!.OutboundConnections[connection],  Does.StartWith("Connected"));
            });

        }

        #endregion

        #region O8_Reconnect_HangsUpThenDials()

        /// <summary>
        /// O8: Reconnect; the address it is connected to is removed. It hangs up, then
        /// dials, and is taken at the other node.
        /// </summary>
        [Test]
        public async Task O8_Reconnect_HangsUpThenDials()
        {

            await AStation(new DNSChangeSettings(OnDNSChange.Reconnect, 0, null, null));

            var from  = ConnectedTo()!;
            var to    = Other(from);

            zone!.Set(A(to));

            Assert.That(await Within(() => ConnectedTo() == to &&
                                           station!.OutboundConnections[connection].StartsWith("Connected", StringComparison.Ordinal)),
                        Is.True, $"it was not dialled again: at {ConnectedTo()}, {station!.OutboundConnections[connection]}, events {String.Join("; ", events)}");

            Assert.That(await Within(() => EventsOf("DNSPushMovedTarget").Length == 1),
                        Is.True, $"no DNSPushMovedTarget: events {String.Join("; ", events)}");

            Assert.That(EventsOf("DNSPushMovedTarget")[0], Is.EqualTo($"csms.example.org: {from} -> {to}; {from} was removed (reconnect)"));

        }

        #endregion

        #region C1_AMoveToTheSameServer_PresentsTheToken_AndReplacesTheOldConnectionAtOnce()

        /// <summary>
        /// The other address of the name is the same server: without proof, a second connection of the
        /// identity is probed there and refused while the first answers. The token of the connection the
        /// station has (white paper "EVQI Transport", section 12.5) replaces it at once.
        /// </summary>
        [Test]
        public async Task C1_AMoveToTheSameServer_PresentsTheToken_AndReplacesTheOldConnectionAtOnce()
        {

            var server = TLSNode();

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, null), OverTLS: true);

            var from   = ConnectedTo()!;
            var to     = Other(from);
            var first  = server.ConnectionsOf(server.IdentityOf(server.WebSocketConnections.Single())!).Single();
            var token  = server.ContinuityTokenOf(first);

            Assert.That(token,        Is.Not.Null, "the server gives a token over wss://");
            Assert.That(TokenKept(),  Is.EqualTo(token), "the station keeps it on disk, per endpoint");

            zone!.Set(A(to));

            Assert.That(await Within(() => EventsOf("DNSPushMovedTarget").Length == 1 && ConnectedTo() == to),
                        Is.True, $"it did not move: at {ConnectedTo()}, events {String.Join("; ", events)}, {station!.OutboundConnections[connection]}");

            var now = server.ConnectionsOf(server.IdentityOf(first) ?? tlsDuplicates.Single().Identity);

            Assert.Multiple(() => {
                Assert.That(tlsDuplicates.Select(duplicate => duplicate.Decision),  Is.EqualTo(new[] { WebSocketDuplicateDecision.ReplacedByContinuity }));
                Assert.That(EventsOf("DNSChangeMoveFailed"),                        Is.Empty);
                Assert.That(boots,                                                  Is.EqualTo(1), "a move is not a restart");
                Assert.That(now,                                                    Has.Count.EqualTo(1));
                Assert.That(TokenKept(),                                            Is.Not.EqualTo(token).And.EqualTo(server.ContinuityTokenOf(now.Single())),
                                                                                    "the new connection's token is kept");
                Assert.That(station!.RegistrationJSON()["2.1"]?["state"]?.Value<String>(),  Is.EqualTo("Accepted"));
            });

            // The old connection was superseded by the station's own newer one: no back-off, no loss.
            Assert.That(await Within(() => station!.OutboundConnections[connection].StartsWith("Connected", StringComparison.Ordinal), 5),
                        Is.True, station!.OutboundConnections[connection]);

        }

        #endregion

        #region C2_WithoutTokens_TheSameServerRefusesTheMove_AndItStays()

        /// <summary>
        /// The same move against a server that gives no tokens: its probe finds the old connection alive and
        /// refuses the new one with 409, and the station stays where it is.
        /// </summary>
        [Test]
        public async Task C2_WithoutTokens_TheSameServerRefusesTheMove_AndItStays()
        {

            var server = TLSNode();

            server.ContinuityTokens = false;

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, null), OverTLS: true);

            var from = ConnectedTo()!;

            Assert.That(TokenKept(), Is.Null, "a server that gives none leaves none to keep");

            zone!.Set(A(Other(from)));

            Assert.That(await Within(() => EventsOf("DNSChangeMoveFailed").Length == 1),
                        Is.True, $"no DNSChangeMoveFailed: events {String.Join("; ", events)}");

            Assert.Multiple(() => {
                Assert.That(EventsOf("DNSChangeMoveFailed")[0],                     Does.Contain("answered 409"));
                Assert.That(tlsDuplicates.Select(duplicate => duplicate.Decision),  Is.Not.Empty.And.All.EqualTo(WebSocketDuplicateDecision.Refused));
                Assert.That(ConnectedTo(),                                          Is.EqualTo(from));
                Assert.That(station!.OutboundConnections[connection],               Does.StartWith("Connected"));
                Assert.That(boots,                                                  Is.EqualTo(1));
            });

        }

        #endregion

        #region C3_TheToken_IsKeptOnDisk_ForItsEndpoint_AndReadAgain()

        /// <summary>
        /// The token survives a restart (decision 22): it is written beside the station's connections, per
        /// endpoint, and what reads that directory again finds it - the token of the connection the station
        /// has, and after a move the token of the new one.
        /// </summary>
        [Test]
        public async Task C3_TheToken_IsKeptOnDisk_ForItsEndpoint_AndReadAgain()
        {

            var server = TLSNode();

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, null), OverTLS: true);

            var current = server.WebSocketConnections.Single(webSocket => !webSocket.IsClosed);
            var again   = new ContinuityTokenStore(station!.Connections.Path);

            Assert.Multiple(() => {
                Assert.That(server.ContinuityTokenOf(current),          Is.Not.Null);
                Assert.That(again.TokenFor(URL.Parse(TLSEndpoint)),     Is.EqualTo(server.ContinuityTokenOf(current)));
                Assert.That(again.Count,                                Is.EqualTo(1));
                Assert.That(File.ReadAllText(Path.Combine(station.Connections.Path, ContinuityTokenStore.FileName)),
                                                                        Does.Contain(URL.Parse(TLSEndpoint).ToString()));
            });

        }

        #endregion


    }

}
