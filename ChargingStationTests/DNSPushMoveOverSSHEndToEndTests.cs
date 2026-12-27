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

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.Mail;
using org.GraphDefined.Vanaheimr.Hermod.Messaging;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Server;

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.Connections;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// An ssh:// connection that follows a pushed change of its name (white paper "DNS
    /// Push in Operation", sections 3.3, 3.4 and 3.7): the station dials its CSMS over
    /// SSH by a name with two addresses - two nodes of the CSMS, on 127.0.0.1 and
    /// 127.0.0.2, on one port -, subscribes to that name at its name server over SSH, and
    /// the address it is connected to is removed from the zone. The whole SSH connection
    /// moves, and the host key pin of the connection applies to the new node as to the old.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class DNSPushMoveOverSSHEndToEndTests
    {

        #region (class) SshCSMSNode

        /// <summary>
        /// A node of a CSMS over SSH, of the least kind: it lets in every key, welcomes every
        /// HELLO, accepts every BootNotification and answers whatever else with nothing.
        /// </summary>
        private sealed class SshCSMSNode : IAsyncDisposable
        {

            private readonly ConcurrentQueue<String>  actions  = new ();

            public SshServer                          Server       { get; }
            public SshMessageServer                   Messages     { get; }
            public ConcurrentQueue<SshMessageConnection>  Seen     { get; } = new ();

            public Int32 Hellos => hellos;
            private Int32 hellos;

            public Int32 Boots => actions.Count(action => action == "BootNotification");

            private sealed class Door : ISshUserAuthenticator
            {

                public IReadOnlyList<String> OfferedMethods
                    => [ UserAuthentication.PublicKeyMethod ];

                public ValueTask<Boolean> AuthorizePublicKeyAsync(SshPublicKeyAuthRequest Request, CancellationToken CancellationToken = default)
                    => ValueTask.FromResult(true);

                public ValueTask<Boolean> AuthorizePasswordAsync(User_Id Username, String Password, CancellationToken CancellationToken = default)
                    => ValueTask.FromResult(false);

                public ISshKeyboardInteractiveFactor? GetKeyboardInteractive(User_Id Username)
                    => null;

                public ValueTask<Boolean> AuthorizeSessionBoundTotpAsync(User_Id Username, String Totp, ReadOnlyMemory<Byte> SessionId, System.Net.IPAddress? Client, CancellationToken CancellationToken = default)
                    => ValueTask.FromResult(false);

            }

            public SshCSMSNode(ISshHostKey HostKey)
            {

                Messages = new SshMessageServer(new SshMessageServerOptions {
                               Subsystem     = "ocpp@open.charging.cloud",
                               Subprotocols  = [ "ocpp2.1", "ocpp2.0.1", "ocpp1.6" ]
                           });

                Messages.ValidateHello = (server, context, hello, subprotocol, cancellationToken) => {
                                             Interlocked.Increment(ref hellos);
                                             return ValueTask.FromResult(SshHelloVerdict.Accept());
                                         };

                Messages.OnTextMessageReceived += async (timestamp, sender, connection, text, cancellationToken) => {

                    if (!Seen.Contains(connection))
                        Seen.Enqueue(connection);

                    var message = JArray.Parse(text);

                    if (message[0].Value<Int32>() != 2)
                        return;

                    var action = message[2].Value<String>()!;

                    actions.Enqueue(action);

                    var answer = new JArray(3, message[1], action switch {

                                     "BootNotification"  => new JObject(
                                                                new JProperty("status",       "Accepted"),
                                                                new JProperty("currentTime",  DateTimeOffset.UtcNow.ToString("o")),
                                                                new JProperty("interval",     300)
                                                            ),

                                     "Heartbeat"         => new JObject(
                                                                new JProperty("currentTime",  DateTimeOffset.UtcNow.ToString("o"))
                                                            ),

                                     _                   => new JObject()

                                 });

                    await connection.SendTextMessage(answer.ToString(Formatting.None), cancellationToken);

                };

                Server = new SshServer(new SshServerOptions {
                             HostKeys       = [ HostKey ],
                             Authenticator  = new Door(),
                             Subsystems     = (session, name, cancellationToken) =>
                                                  ValueTask.FromResult(name == Messages.Subsystem ? Messages.Handler : null)
                         });

            }

            public Task Start(IPv4Address Address, IPPort Port)
                => Server.StartAsync(new IPSocket(Address, Port), CancellationToken.None).AsTask();

            public IPPort Port
                => Server.LocalEndPoint.Port;

            public ValueTask DisposeAsync()
                => Server.DisposeAsync();

        }

        #endregion

        #region Data

        private static readonly ISshHostKey     hostKey      = SshHostKey.GenerateEd25519();
        private static readonly ISshHostKey     otherKey     = SshHostKey.GenerateEd25519();
        private static readonly ISshHostKey     stationKey   = SshHostKey.GenerateEd25519();
        private static readonly String          print        = SshFingerprint.Sha256(hostKey.PublicKeyBlob);
        private static readonly DNSServiceName  CSMSName     = DNSServiceName.Parse("csms.example.org.");

        private String                                        directory    = "";
        private ChargingStation?                              station;
        private readonly Dictionary<String, SshCSMSNode>      nodes        = [];
        private readonly List<IAsyncDisposable>               disposing    = [];
        private InMemoryDNSZone?                              zone;
        private IPPort                                        nameServerPort;
        private IPPort                                        csmsPort;
        private String                                        connection   = "";
        private readonly ConcurrentQueue<(String Type, String TechInfo)>  events  = new ();

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task ANameServer()
        {

            directory = TestStations.TemporaryDirectory("dns-push-move-ssh");
            events.Clear();

            (zone, nameServerPort) = await NameServer();

        }

        [TearDown]
        public async Task TakeThemAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            foreach (var node in nodes.Values)
            {
                try { await node.DisposeAsync(); } catch (Exception) { }
            }

            foreach (var disposable in Enumerable.Reverse(disposing))
            {
                try { await disposable.DisposeAsync(); } catch (Exception) { }
            }

            station = null;
            nodes.    Clear();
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

        #region (private) Nodes(SecondKey)

        /// <summary>
        /// Two nodes of the CSMS over SSH, on one port of 127.0.0.1 and 127.0.0.2: both with
        /// the host key the station pins, or the second with another one.
        /// </summary>
        private async Task Nodes(ISshHostKey SecondKey)
        {

            var first   = new SshCSMSNode(hostKey);
            await first.Start(IPv4Address.Parse("127.0.0.1"), IPPort.Auto);

            csmsPort    = first.Port;

            var second  = new SshCSMSNode(SecondKey);
            await second.Start(IPv4Address.Parse("127.0.0.2"), csmsPort);

            nodes["127.0.0.1"] = first;
            nodes["127.0.0.2"] = second;

        }

        #endregion

        #region (private) AStation(DNSChanges, SecondKey = null)

        /// <summary>
        /// The station, connected over SSH by the name of the CSMS to one of its nodes - the
        /// host key pinned - and accepted there, subscribed to that name at the name server
        /// over SSH; its peer follows DNS changes as given.
        /// </summary>
        private async Task AStation(DNSChangeSettings DNSChanges, ISshHostKey? SecondKey = null)
        {

            await Nodes(SecondKey ?? hostKey);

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

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("The CSMS over SSH, by its name"), URL.Parse($"ssh://cs001@csms.example.org:{csmsPort}"), "CSMS", true, null, null,
                                                             out var id, out error, OCPPVersion: "2.1", SshHostKey: print),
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

        #region (private) ConnectedTo() / Status() / EventsOf(Type) / Other(Address) / PeerAt()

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

        /// <summary>
        /// Where the SSH connection of the peer csms.example.org runs to now.
        /// </summary>
        private String? PeerAt()
        {

            if (station!.SSHPeerTo(DomainName.Parse("csms.example.org"))?.Connection.Current?.RemoteSocket?.IPAddress.ToString() is not String at ||
                !System.Net.IPAddress.TryParse(at, out var address))
            {
                return null;
            }

            return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();

        }

        private static Int32 Boots(IEnumerable<SshCSMSNode> Nodes)
            => Nodes.Sum(node => node.Boots);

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


        #region S1_TheAddressItIsConnectedTo_IsRemoved_TheSSHConnectionMoves()

        /// <summary>
        /// The address the ssh:// connection runs to is removed from the name; MoveOnRemoval,
        /// spread 0. The station makes a new SSH connection to the other node - which shows
        /// the pinned host key -, opens OCPP on it as the same identity, makes it the SSH
        /// peer's connection, closes the OCPP channel on the old one with 1001 and the old
        /// SSH connection with it, and says DNSPushMovedTarget - without a second
        /// BootNotification.
        /// </summary>
        [Test]
        public async Task S1_TheAddressItIsConnectedTo_IsRemoved_TheSSHConnectionMoves()
        {

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, null));

            var from  = ConnectedTo()!;
            var to    = Other(from);
            var old   = nodes[from].Seen.Single();

            Assert.That(Status().Current,          Is.True);
            Assert.That(Boots(nodes.Values),       Is.EqualTo(1));
            Assert.That(PeerAt(),                  Is.EqualTo(from), "the OCPP channel is not on the SSH peer's connection");

            zone!.Set(A(to));

            Assert.That(await Within(() => EventsOf("DNSPushMovedTarget").Length == 1 && ConnectedTo() == to),
                        Is.True, $"it did not move: at {ConnectedTo()}, events {String.Join("; ", events)}, {station!.OutboundConnections[connection]}");

            Assert.That(await Within(() => old.CloseInfo is not null && nodes[to].Seen.Count == 1 && PeerAt() == to),
                        Is.True, $"the old connection was not closed, or the peer not moved: {old.CloseInfo}, at {PeerAt()}");

            Assert.Multiple(() => {
                Assert.That(EventsOf("DNSPushMovedTarget")[0],                              Is.EqualTo($"csms.example.org: {from} -> {to}; {from} was removed"));
                Assert.That(old.CloseInfo!.Code,                                            Is.EqualTo(MessageCloseCode.GoingAway));
                Assert.That(nodes[to].Hellos,                                               Is.EqualTo(1));
                Assert.That(Boots(nodes.Values),                                            Is.EqualTo(1), "a move is not a restart");
                Assert.That(Status().Current,                                               Is.True);
                Assert.That(Status().MovesInTheLastHour,                                    Is.EqualTo(1));
                Assert.That(station!.OutboundConnections[connection],                       Does.StartWith("Connected"));
                Assert.That(station.RegistrationJSON()["2.1"]?["state"]?.Value<String>(),  Is.EqualTo("Accepted"));
                Assert.That(EventsOf("DNSChangeMoveFailed"),                                Is.Empty);
                Assert.That(station.DNSPushStatusOf(station.DNSServers[0]),                 Is.EqualTo(DNSPushStatus.Subscribed));
            });

        }

        #endregion

        #region S2_TheOtherNodeShowsAnotherHostKey_ItStays()

        /// <summary>
        /// The pin applies to the new target as to the old (section 3.7): the other node
        /// shows another host key than the one pinned. No move: the old SSH connection stays,
        /// and DNSChangeMoveFailed says it was not believed.
        /// </summary>
        [Test]
        public async Task S2_TheOtherNodeShowsAnotherHostKey_ItStays()
        {

            // First the name has only the node whose host key is pinned.
            zone!.Set(A("127.0.0.1"));

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, null), otherKey);

            var from = ConnectedTo()!;

            Assert.That(from, Is.EqualTo("127.0.0.1"), "the station got through to the node whose host key is not pinned");

            var to   = Other(from);

            zone!.Set(A(to));

            Assert.That(await Within(() => EventsOf("DNSChangeMoveFailed").Length == 1),
                        Is.True, $"no DNSChangeMoveFailed: events {String.Join("; ", events)}");

            Assert.Multiple(() => {
                Assert.That(EventsOf("DNSChangeMoveFailed")[0],         Does.StartWith($"csms.example.org: {to} was not believed"));
                Assert.That(ConnectedTo(),                              Is.EqualTo(from));
                Assert.That(PeerAt(),                                   Is.EqualTo(from));
                Assert.That(nodes[from].Seen.Single().CloseInfo,        Is.Null, "the old connection was closed");
                Assert.That(nodes[to].Hellos,                           Is.Zero, "OCPP was opened at a server that was not believed");
                Assert.That(station!.OutboundConnections[connection],  Does.StartWith("Connected"));
                Assert.That(EventsOf("DNSPushMovedTarget"),             Is.Empty);
                Assert.That(Boots(nodes.Values),                        Is.EqualTo(1));
            });

        }

        #endregion

        #region S3_Reconnect_HangsUpFirst_ThenDials()

        /// <summary>
        /// onDNSChange Reconnect: the SSH connection closes first, and the connection is
        /// dialled again as any - with a BootNotification, as after any new connection.
        /// </summary>
        [Test]
        public async Task S3_Reconnect_HangsUpFirst_ThenDials()
        {

            await AStation(new DNSChangeSettings(OnDNSChange.Reconnect, 0, null, null));

            var from  = ConnectedTo()!;
            var to    = Other(from);
            var old   = nodes[from].Seen.Single();

            zone!.Set(A(to));

            Assert.That(await Within(() => EventsOf("DNSPushMovedTarget").Length == 1 && ConnectedTo() == to &&
                                           station!.OutboundConnections[connection].StartsWith("Connected", StringComparison.Ordinal)),
                        Is.True, $"it was not dialled again: at {ConnectedTo()}, events {String.Join("; ", events)}, {station!.OutboundConnections[connection]}");

            Assert.Multiple(() => {
                Assert.That(EventsOf("DNSPushMovedTarget")[0],  Is.EqualTo($"csms.example.org: {from} -> {to}; {from} was removed (reconnect)"));
                Assert.That(old.CloseInfo,                      Is.Not.Null, "the old connection was not closed");
                Assert.That(nodes[to].Hellos,                   Is.EqualTo(1));
                Assert.That(PeerAt(),                           Is.EqualTo(to));
                Assert.That(Status().MovesInTheLastHour,        Is.EqualTo(1));
            });

        }

        #endregion

        #region S4_NoNameServerAnswersWhenItIsDue_ItStaysPlanned_AndMovesOnceOneDoes()

        /// <summary>
        /// When the move is due, no name server answers: it stays planned, the connection
        /// stays up, and nothing is said of no address being left. Once the name server
        /// answers again - asked, and no longer subscribed to, so without another push -, the
        /// SSH connection moves.
        /// </summary>
        [Test]
        public async Task S4_NoNameServerAnswersWhenItIsDue_ItStaysPlanned_AndMovesOnceOneDoes()
        {

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 8, null, null));

            station!.DNSChangeAskAgainAfter = TimeSpan.FromMilliseconds(500);

            void NameServerAt(IPPort Port)
                => Assert.That(station.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                                     { "servers": [ { "address": "127.0.0.1", "port": {{Port}}, "transport": "SSH",
                                                                                      "ssh": { "hostKeyPins": [ "{{print}}" ] } } ],
                                                                       "queryTimeoutSeconds": 2, "maxRetries": 0, "useCache": false }
                                                                     """), out var error),
                               Is.True, error);

            NameServerAt(nameServerPort);

            var from  = ConnectedTo()!;
            var to    = Other(from);

            // Its moment is drawn: again, where it would come before the name server is gone.
            while (true)
            {

                zone!.Set(A(to));
                await station.ReconsiderConnectionsToAsync("csms.example.org");

                Assert.That(Status().MoveAt, Is.Not.Null, $"no move is planned: {String.Join("; ", events)}");

                if (Status().MoveAt - DateTimeOffset.UtcNow > TimeSpan.FromSeconds(3))
                    break;

                zone.Set(A(from), A(to));
                await station.ReconsiderConnectionsToAsync("csms.example.org");

                Assert.That(Status().MoveAt, Is.Null, "the move is not called off");

            }

            // Port 1 of this host: nobody listens there.
            NameServerAt(IPPort.Parse(1));

            Assert.That(await Within(() => Status().Pending?.Contains("could not be asked") == true),
                        Is.True, $"the move did not stay planned: {Status()}, events {String.Join("; ", events)}");

            Assert.Multiple(() => {
                Assert.That(ConnectedTo(),       Is.EqualTo(from));
                Assert.That(Status().MoveAt,     Is.Not.Null);
                Assert.That(events,              Is.Empty);
                Assert.That(nodes[to].Hellos,    Is.Zero);
            });

            NameServerAt(nameServerPort);

            Assert.That(await Within(() => EventsOf("DNSPushMovedTarget").Length == 1 && ConnectedTo() == to && PeerAt() == to),
                        Is.True, $"it did not move: {Status()}, events {String.Join("; ", events)}");

            Assert.Multiple(() => {
                Assert.That(events,              Has.Count.EqualTo(1));
                Assert.That(nodes[to].Hellos,    Is.EqualTo(1));
                Assert.That(Status().Current,    Is.True);
            });

        }

        #endregion

    }

}
