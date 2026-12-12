/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of the Charging Station <https://github.com/OpenChargingCloud/ChargingStation>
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
using cloud.charging.open.protocols.OCPPv2_1.CSMS;
using cloud.charging.open.protocols.WWCP.Node;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// GetDNSSubscriptions and TestDNSPush over OCPP 2.1 (white paper "DNS Push in
    /// Operation", sections 5.2 and 5.3; test criteria O17, O19 and O20, in P1): a CSMS
    /// asks the station what it holds at its name server over SSH, and has it subscribe
    /// to a probe name, which it changes, and is told Subscribed, then Completed - by
    /// NotifyDNSPushTestResult, to the CSMS that asked.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class DNSSubscriptionTestsEndToEndTests
    {

        #region Data

        private static readonly ISshHostKey     hostKey     = SshHostKey.GenerateEd25519();
        private static readonly ISshHostKey     stationKey  = SshHostKey.GenerateEd25519();
        private static readonly String          print       = SshFingerprint.Sha256(hostKey.PublicKeyBlob);
        private static readonly DNSServiceName  CSMSName    = DNSServiceName.Parse("csms.example.org.");
        private static readonly DNSServiceName  Probe       = DNSServiceName.Parse("7f3a.push-test.example.org.");

        private String                                       directory   = "";
        private ChargingStation?                             station;
        private OCPPv2_1.CSMS.TestCSMSNode?                  csms;
        private OCPPWebSocketServer?                         server;
        private readonly List<IAsyncDisposable>              disposing   = [];
        private InMemoryDNSZone?                             zone;
        private IPPort                                       nameServerPort;
        private String                                       connection  = "";
        private NetworkingNode_Id?                           booted;
        private readonly ConcurrentQueue<OCPPv2_1.CS.NotifyDNSPushTestResultRequest>  told  = new ();

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task ANameServerACSMSAndAStation()
        {

            directory = TestStations.TemporaryDirectory("dns-push-tests");
            told.Clear();
            booted = null;

            (zone, nameServerPort) = await NameServer();

            csms   = new OCPPv2_1.CSMS.TestCSMSNode(
                         Id:                NetworkingNode_Id.Parse("csmsA"),
                         VendorName:        "GraphDefined",
                         Model:             "A CSMS that tests DNS Push",
                         HTTPAPI_Disabled:  true
                     );

            server = csms.AttachWebSocketServer(
                         IPAddress:              IPv4Address.Parse("127.0.0.1"),
                         RequireAuthentication:  false,
                         DisableWebSocketPings:  true,
                         AutoStart:              true
                     );

            // The station as the CSMS knows it: by the source of its BootNotification.
            csms.OCPP.IN.OnBootNotificationRequestReceived += (timestamp, sender, connection, request, cancellationToken) => {
                booted = request.NetworkPath.Source;
                return Task.CompletedTask;
            };

            csms.OCPP.IN.OnNotifyDNSPushTestResultRequestReceived += (timestamp, sender, connection, request, cancellationToken) => {
                told.Enqueue(request);
                return Task.CompletedTask;
            };

            await AStation();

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

            if (server is not null)
                await server.DisposeAsync();

            foreach (var disposable in Enumerable.Reverse(disposing))
            {
                try { await disposable.DisposeAsync(); } catch (Exception) { }
            }

            station = null;
            server  = null;
            csms    = null;

            disposing.Clear();
            TestStations.Remove(directory);

        }

        #endregion

        #region (private) NameServer() / AStation()

        /// <summary>
        /// A name server of "example.org" behind an SSH server, with DNS Push, which lets
        /// the station's key in: the CSMS, and the probe with TXT "t1".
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
                           Add(new A  (CSMSName, DNSQueryClasses.IN, TimeSpan.FromSeconds(300), IPv4Address.Parse("127.0.0.1"))).
                           Add(new TXT(Probe,    DNSQueryClasses.IN, TimeSpan.FromSeconds(300), "t1"));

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

        /// <summary>
        /// The station, connected by the name of the CSMS and accepted there, subscribed to
        /// that name at the name server over SSH.
        /// </summary>
        private async Task AStation()
        {

            var at = Path.Combine(directory, "station");
            Directory.CreateDirectory(Path.Combine(at, WWCPNode.DefaultSSHDirectory));
            await SshKeyGenerator.WriteKeyPairAsync(stationKey, Path.Combine(at, WWCPNode.DefaultSSHDirectory, WWCPNode.DNSSSHClientKeyFileName));

            station = TestStations.New(at, TestStations.Offline, WithDisplay: false);

            Assert.That(station.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                              { "servers": [ { "id": "dns-1", "address": "127.0.0.1", "port": {{nameServerPort}}, "transport": "SSH", "push": true,
                                                                               "ssh": { "hostKeyPins": [ "{{print}}" ] } } ],
                                                                "queryTimeoutSeconds": 5, "maxRetries": 0 }
                                                              """), out var error),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("The CSMS, by its name"), URL.Parse($"ws://csms.example.org:{server!.IPPort}/cs001"), "CSMS", true, null, null,
                                                             out var id, out error, OCPPVersion: "2.1"),
                        Is.True, error);

            connection = id!;

            var started = station = await TestStations.Booted(station, at);

            Assert.That(await Within(() => started.OutboundConnections[connection].StartsWith("Connected", StringComparison.Ordinal) &&
                                           started.RegistrationJSON()["2.1"]?["state"]?.Value<String>() == "Accepted" && booted is not null &&
                                           started.DNSPushStatusOf(started.DNSServers[0]) == DNSPushStatus.Subscribed),
                        Is.True,
                        $"the station did not get connected, accepted and subscribed: {started.OutboundConnections[connection]}, {started.RegistrationJSON()}");

        }

        private SourceRouting TheStation
            => SourceRouting.To(booted!.Value);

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


        #region O17_TheCSMSAsks_WhatTheStationHolds

        /// <summary>
        /// O17: GetDNSSubscriptions - the name of the CSMS subscribed at dns-1 over SSH and
        /// used by the station's connection, its records with includeRecords, and that
        /// connection dialled through the name to 127.0.0.1, current. A name server that is
        /// not there is UnknownServer.
        /// </summary>
        [Test]
        public async Task O17_TheCSMSAsks_WhatTheStationHolds()
        {

            Assert.That(await Within(() => station!.DNSSubscriptions()["subscriptions"]!.Any(subscription => subscription.Value<String>("name")  == "csms.example.org" &&
                                                                                                          subscription.Value<String>("type")  == "A" &&
                                                                                                          subscription.Value<String>("state") == "Subscribed")),
                        Is.True, station!.DNSSubscriptions().ToString());

            var response = await csms!.GetDNSSubscriptions(TheStation, IncludeRecords: true);

            Assert.That(response.Status, Is.EqualTo(OCPPv2_1.GenericStatus.Accepted), response.StatusInfo?.ToString());

            var held = response.Subscriptions.Single(subscription => subscription.Name == "csms.example.org" && subscription.Type == "A");
            var made = response.Connections.  Single(following    => following.ConnectionId == connection);

            Assert.Multiple(() => {
                Assert.That(held.ServerId,                                  Is.EqualTo("dns-1"));
                Assert.That(held.Transport,                                 Is.EqualTo("SSH"));
                Assert.That(held.State,                                     Is.EqualTo("Subscribed"));
                Assert.That(held.Since,                                     Is.Not.Null);
                Assert.That(held.UsedBy,                                    Is.EqualTo(new[] { connection }));
                Assert.That(held.Records.Select(record => record.Value),    Is.EqualTo(new[] { "127.0.0.1" }));
                Assert.That(made.DialledThrough,                            Is.EqualTo(new[] { "csms.example.org A 127.0.0.1" }));
                Assert.That(made.Current,                                   Is.True);
                Assert.That(made.OnDNSChange,                               Is.EqualTo("MoveOnRemoval"));
                Assert.That(response.Proxied,                               Is.Empty, "no push proxy");
            });

            var unknown = await csms.GetDNSSubscriptions(TheStation, ServerId: "dns-9");

            Assert.Multiple(() => {
                Assert.That(unknown.Status,                  Is.EqualTo(OCPPv2_1.GenericStatus.Rejected));
                Assert.That(unknown.StatusInfo?.ReasonCode,  Is.EqualTo("UnknownServer"));
            });

        }

        #endregion

        #region O19_AProbeChanged_IsToldToTheCSMSThatAsked

        /// <summary>
        /// O19: TestDNSPush answered Accepted at once; NotifyDNSPushTestResult Subscribed
        /// with "t1", the probe changed to "t2", and Completed with Received - both to the
        /// CSMS that asked, which the station's log names by its connection, as for QueryDNS.
        /// </summary>
        [Test]
        public async Task O19_AProbeChanged_IsToldToTheCSMSThatAsked()
        {

            var said = new ConcurrentQueue<String>();
            station!.Log.OnLogged += entry => said.Enqueue(entry.Message);

            var response = await csms!.TestDNSPush(TheStation, 7, Probe.FullName.TrimEnd('.'), "\"t2\"", Timeout: TimeSpan.FromSeconds(20));

            Assert.That(response.Status, Is.EqualTo(OCPPv2_1.GenericStatus.Accepted), response.StatusInfo?.ToString());

            Assert.That(await Within(() => told.Count >= 1), Is.True, "no Subscribed");

            var subscribed = told.First();

            Assert.Multiple(() => {
                Assert.That(subscribed.TestRequestId,                         Is.EqualTo(7));
                Assert.That(subscribed.Stage,                                 Is.EqualTo("Subscribed"));
                Assert.That(subscribed.ServerId,                              Is.EqualTo("dns-1"));
                Assert.That(subscribed.Transport,                             Is.EqualTo("SSH"));
                Assert.That(subscribed.SubscribedAt,                          Is.Not.Null);
                Assert.That(subscribed.Records.Select(record => record.Value), Is.EqualTo(new[] { "\"t1\"" }));
            });

            zone!.Set(new TXT(Probe, DNSQueryClasses.IN, TimeSpan.FromSeconds(300), "t2"));

            Assert.That(await Within(() => told.Count >= 2), Is.True, "no Completed");

            var completed = told.Last();

            Assert.Multiple(() => {
                Assert.That(completed.Stage,                                  Is.EqualTo("Completed"));
                Assert.That(completed.Outcome,                                Is.EqualTo("Received"));
                Assert.That(completed.ReceivedAt,                             Is.Not.Null);
                Assert.That(completed.Records.Select(record => record.Value), Is.EqualTo(new[] { "\"t2\"" }));
                Assert.That(station.DNSPushTestState!.Value<String>("askedBy"), Does.EndWith("' over OCPP"));
                Assert.That(said,                                             Has.Some.Contains("' over OCPP asked this charging station to test DNS Push with 7f3a.push-test.example.org/TXT"));
                Assert.That(said,                                             Has.Some.Contains("DNS Push test 7 of 7f3a.push-test.example.org/TXT").And.Contains("Received"));
            });

        }

        #endregion

        #region O20_AnAddress_IsNotPermitted

        /// <summary>
        /// O20 as the station decides it: an address is no name to subscribe to - Rejected
        /// with NotPermitted, and nothing told after it.
        /// </summary>
        [Test]
        public async Task O20_AnAddress_IsNotPermitted()
        {

            var response = await csms!.TestDNSPush(TheStation, 8, "192.0.2.1", "\"t2\"");

            Assert.Multiple(() => {
                Assert.That(response.Status,                  Is.EqualTo(OCPPv2_1.GenericStatus.Rejected));
                Assert.That(response.StatusInfo?.ReasonCode,  Is.EqualTo("NotPermitted"));
            });

            await Task.Delay(500);

            Assert.That(told, Is.Empty);

        }

        #endregion

    }

}
