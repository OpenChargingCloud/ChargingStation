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

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;

using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.WWCP.Node.KeyPins;
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.Serving;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.SSH;
using cloud.charging.open.protocols.WWCP.WebSockets;

using ConnectionType = cloud.charging.open.protocols.WWCP.Node.Connections.ConnectionType;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The station below a Local Controller (white paper "DNS Push for OCPP", work plan
    /// step 7c): its name server is the Local Controller's DNS over TLS service, "dns.tls",
    /// which knows it by its client certificate and pushes it what changes upstream.
    /// </summary>
    public partial class DNSPushMoveEndToEndTests
    {

        #region (class) LocalController

        /// <summary>
        /// A Local Controller as far as its DNS over TLS service goes: a node with a message
        /// server for stations, switched off, whose logins the service asks.
        /// </summary>
        internal sealed class LocalController : WWCPNode
        {

            private sealed class Overlay() : AWWCPNetworkingNode(NetworkingNode_Id.Parse("lc"))
            {

                public WWCPWebSocketServer Attach(MessageWebSocketServerSettings Settings)
                {

                    var server = new WWCPWebSocketServer(
                                     this,
                                     Settings.Address,
                                     Settings.TCPPort,
                                     Settings.HTTPServiceName,
                                     Settings.Description,
                                     RequireAuthentication:  false,
                                     SecWebSocketProtocols:  Settings.SecWebSocketProtocols,
                                     AutoStart:              false
                                 );

                    WireWebSocketServer(server);

                    return server;

                }

                public WWCPSshServer AttachSSH(String Version)
                    => AttachSshServer(new WWCPSshServer(this, SubsystemName, [ $"ocpp{Version}" ]));

            }

            private const String      SubsystemName  = "ocpp@tests.open.charging.cloud";

            private readonly Overlay  overlay        = new ();

            public MessageServer      Stations       { get; }

            public LocalController(String     Directory,
                                   DNSClient  Upstream)

                : base(HTTPPort:          TestPorts.Free(),
                       AccountsPath:      Path.Combine(Directory, "accounts"),
                       ConfigFile:        new WWCPConfigFile(Path.Combine(Directory, WWCPConfigFile.DefaultFileName)),
                       CertificatesPath:  Path.Combine(Directory, "certificates"),
                       DNSClient:         Upstream,
                       LogToConsole:      false,
                       BridgeDebugLog:    false)

            {

                UseConnections(new ConnectionRules {
                                   Types                  = [ ConnectionType.CSMS ],
                                   NamesTheNodeItLeadsTo  = false
                               },
                               "lc@tests",
                               "ocpp");

                Stations = AddMessageServer(
                               new MessageServerProtocol(
                                   "OCPP",
                                   ConnectionUse.OCPP,
                                   [ "2.1" ],
                                   version    => [ $"ocpp{version}" ],
                                   connection => [ "ocpp2.1" ],
                                   SubsystemName,
                                   () => overlay,
                                   (version, settings) => overlay.Attach(settings),
                                   overlay.AttachSSH
                               ),
                               new MessageServerSetup(
                                   new MessageServerConfiguration(Enabled: false, TCPPort: TestPorts.Free()),
                                   IPPort.Parse(2358),
                                   "ocpp",
                                   "charging station",
                                   new WebSocketSignInWords {
                                       Port         = "the WebSocket port of OCPP",
                                       Who          = "A charging station",
                                       PinnedLogin  = "the charging station",
                                       Realm        = "OCPP",
                                       Tags         = [ "ocpp", "station" ],
                                       InboundTags  = [ "ocpp", "station" ]
                                   },
                                   [ "ocpp", "station" ]
                               )
                           );

            }

        }

        #endregion

        #region (class) Stopping(Server)

        /// <summary>
        /// A DNS server that is stopped with everything else of the test.
        /// </summary>
        private sealed class Stopping(DNSServer Server) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
                => await Server.Stop();
        }

        #endregion

        #region (private) ALocalController(Shows) / Identity(Name, Server)

        internal static X509Certificate2 Identity(String Name, Boolean Server)
        {

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

            var request = new CertificateRequest($"CN={Name}", key, HashAlgorithmName.SHA256);

            if (Server)
            {
                var names = new SubjectAlternativeNameBuilder();
                names.AddIpAddress(System.Net.IPAddress.Loopback);
                request.CertificateExtensions.Add(names.Build());
            }

            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid(Server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") ], false));

            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

            return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);

        }

        /// <summary>
        /// A Local Controller that serves DNS over TLS with DNS Push, a client certificate
        /// required, and passes names on to a name server of "example.org" over UDP, which
        /// pushes nothing itself: the Local Controller sees a change there at the end of the
        /// TTL, a second.
        /// </summary>
        /// <param name="Shows">The certificate its DNS over TLS service shows.</param>
        private Task<(LocalController Node, IPPort Port, InMemoryDNSZone Upstream)> ALocalController(X509Certificate2 Shows)

            => ALocalController(Shows, directory, disposing);

        /// <summary>
        /// The same for a test elsewhere.
        /// </summary>
        /// <param name="Shows">The certificate its DNS over TLS service shows.</param>
        /// <param name="directory">The directory of the test.</param>
        /// <param name="disposing">What the test lets go of in the end, the last first.</param>
        internal static async Task<(LocalController Node, IPPort Port, InMemoryDNSZone Upstream)> ALocalController(X509Certificate2        Shows,
                                                                                                                  String                  directory,
                                                                                                                  List<IAsyncDisposable>  disposing)
        {

            var upstream  = new InMemoryDNSZone().Add(Soon("127.0.0.1"), Soon("127.0.0.2"));

            var server    = new DNSServer(new AuthoritativeDNSRequestHandler(upstream),
                                          new DNSServerOptions {
                                              UDPUnicastSocket    = new IPSocket(IPv4Address.Localhost, IPPort.Zero),
                                              EnableUDPMulticast  = false,
                                              EnableTCPUnicast    = false
                                          });

            await server.Start();
            disposing.Add(new Stopping(server));

            var resolver  = new DNSClient(IPv4Address.Localhost,
                                          Port:           server.ActiveUDPUnicastSocket!.Value.Port,
                                          QueryTimeout:   TimeSpan.FromSeconds(3),
                                          UseQueryCache:  false);

            disposing.Add(resolver);

            var at        = Path.Combine(directory, "lc");
            var port      = TestPorts.Free();

            Directory.CreateDirectory(at);

            var node      = await TestPorts.StartedOnFreshPorts(() => {

                port = TestPorts.Free();

                File.WriteAllText(Path.Combine(at, WWCPConfigFile.DefaultFileName),
                                  $$"""
                                  {
                                    "nts":   { "groups": { "legal": { "enabled": false } } },
                                    "dns":   { "tls":  { "enabled": true, "port": {{port}} },
                                               "push": { "enabled": true } }
                                  }
                                  """);

                var made = new LocalController(at, resolver);

                Assert.That(made.Certificates.Import(Shows.Export(X509ContentType.Pkcs12), CertificateKind.TLSServerIdentity, null, "dns-tls", out _, out var refused),
                            Is.True, refused);

                disposing.Add(made);

                return made;

            });

            Assert.That(node.DNSOverTLSServedOn, Is.EqualTo(port), node.DNSOverTLSProblem);

            return (node, port, upstream);

        }

        private static A Soon(String Address)
            => new (CSMSName, DNSQueryClasses.IN, TimeSpan.FromSeconds(1), IPv4Address.Parse(Address));

        #endregion


        #region TheLocalControllersDNSOverTLS_PushesAChange_AndTheStationMoves()

        /// <summary>
        /// The station resolves its CSMS at its Local Controller over TLS and subscribes there,
        /// under the login its client certificate names. The address it is connected to goes
        /// from the zone upstream of the Local Controller, which pushes that; the station moves
        /// to the other node, as with a name server of its own.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task TheLocalControllersDNSOverTLS_PushesAChange_AndTheStationMoves(CancellationToken CancellationToken)
        {

            using var shows     = Identity("lc.example.org", Server: true);
            using var stations  = Identity("cs001",          Server: false);

            var (lc, port, upstream) = await ALocalController(shows);

            Assert.That(lc.Stations.Logins.TryAddKeyPin(User_Id.Parse("cs001"), KeyPin.FromCertificate(stations).ToCurl(), null, null, I18NString.Create("tests"), null, out _, out var error),
                        Is.True, error);

            var id = "";

            await AStation(new DNSChangeSettings(OnDNSChange.MoveOnRemoval, 0, null, null),
                           NameServer: station => {

                               Assert.That(station.Certificates.Import(stations.Export(X509ContentType.Pkcs12), CertificateKind.TLSIdentity, null, "the station", out var entry, out var refused),
                                           Is.True, refused);

                               id = entry!.Id;

                               // Believed as any name server over TLS is: by a root of the store.
                               Assert.That(station.Certificates.Import(System.Text.Encoding.ASCII.GetBytes(shows.ExportCertificatePem()), CertificateKind.TLSRoot, null, "the Local Controller",
                                                                       [ CertificateUsages.DNS ], out _, out refused),
                                           Is.True, refused);

                               return $$"""
                                      { "address": "127.0.0.1", "port": {{port}}, "transport": "TLS",
                                        "certificateId": "{{id}}", "push": true }
                                      """;

                           });

            var from  = ConnectedTo()!;
            var to    = Other(from);

            Assert.Multiple(() => {
                Assert.That(lc.DNSOverTLSConnections.Select(connection => connection.Login).Distinct(),  Is.EqualTo(new[] { "cs001" }));
                Assert.That(lc.DNSPushSubscriptionsOf("cs001"),                                          Is.GreaterThan(0));
                Assert.That(station!.NameServerClientCertificateOf(station.DNSServers[0]),               Is.EqualTo(id));
                Assert.That(Status().Current,                                                            Is.True);
                Assert.That(boots,                                                                       Is.EqualTo(1));
            });

            upstream.Set(Soon(to));

            Assert.That(await Within(() => EventsOf("DNSPushMovedTarget").Length == 1 && ConnectedTo() == to, 30),
                        Is.True, $"it did not move: at {ConnectedTo()}, events {String.Join("; ", events)}, {station!.OutboundConnections[connection]}");

            Assert.That(await Within(() => station!.OutboundConnections[connection].StartsWith("Connected", StringComparison.Ordinal)),
                        Is.True, station!.OutboundConnections[connection]);

            Assert.Multiple(() => {
                Assert.That(EventsOf("DNSPushMovedTarget")[0],               Is.EqualTo($"csms.example.org: {from} -> {to}; {from} was removed"));
                Assert.That(Status().Current,                                Is.True);
                Assert.That(boots,                                           Is.EqualTo(1), "a move is not a restart");
                Assert.That(EventsOf("DNSChangeMoveFailed"),                 Is.Empty);
                Assert.That(station.DNSPushStatusOf(station.DNSServers[0]),  Is.EqualTo(DNSPushStatus.Subscribed));
            });

        }

        #endregion

    }

}
