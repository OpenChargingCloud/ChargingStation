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

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.Mail;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Server;

using cloud.charging.open.protocols.OCPP.WebSockets;
using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.Connections;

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
    public class DNSPushMoveEndToEndTests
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
        /// The servers of the nodes that answer every upgrade 409.
        /// </summary>
        private readonly ConcurrentBag<OCPPWebSocketServer>               refusing  = [];

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task ANameServerAndTwoNodesOfTheCSMS()
        {

            directory = TestStations.TemporaryDirectory("dns-push-move");
            boots     = 0;
            events.Clear();
            refusing.Clear();

            (zone, nameServerPort) = await NameServer();

            // Two nodes of one CSMS, on one port of two addresses.
            CSMSNode("csmsA", IPv4Address.Parse("127.0.0.1"));
            CSMSNode("csmsB", IPv4Address.Parse("127.0.0.2"));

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

            if (servers.Count == 0)
                csmsPort = server.IPPort;

            csmsNodes.Add(node);
            servers.  Add(server);

        }

        #endregion

        #region (private) AStation(DNSChanges)

        /// <summary>
        /// The station, connected by the name of the CSMS to one of its nodes and accepted
        /// there, subscribed to that name at the name server over SSH; its peer follows
        /// DNS changes as given.
        /// </summary>
        private async Task AStation(DNSChangeSettings DNSChanges)
        {

            var at = Path.Combine(directory, "station");

            Directory.CreateDirectory(Path.Combine(at, WWCPNode.DefaultSSHDirectory));

            await SshKeyGenerator.WriteKeyPairAsync(stationKey, Path.Combine(at, WWCPNode.DefaultSSHDirectory, WWCPNode.DNSSSHClientKeyFileName));

            station = TestStations.New(at, TestStations.Offline, WithDisplay: false);

            Assert.That(station.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                              { "servers": [ { "address": "127.0.0.1", "port": {{nameServerPort}}, "transport": "SSH", "push": true,
                                                                               "ssh": { "hostKeyPins": [ "{{print}}" ] } } ],
                                                                "queryTimeoutSeconds": 5, "maxRetries": 0 }
                                                              """), out var error),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("The CSMS, by its name"), URL.Parse($"ws://csms.example.org:{csmsPort}/cs001"), "CSMS", true, null, null,
                                                             out var id, out error, OCPPVersion: "2.1"),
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

    }

}
