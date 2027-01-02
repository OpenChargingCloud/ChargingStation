/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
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

using System.Diagnostics;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Connections;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using CSMS     = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A station with a primary and a second back end, held to the rights of
    /// its peer (Node-Connections-Concept.md, sections 3.6.4 and 3.6.8): the
    /// second one connects by itself, after the primary, and is an observer -
    /// told what the station reports, and asking nothing.
    /// </summary>
    [TestFixture]
    public class RightsOfPeersTests
    {

        #region Data

        private static TimeSpan   Patience
            => TalkingToTheCSMSTests.Patience;

        private String            directory  = "";
        private ChargingStation?  station;
        private CSMS?             primary;
        private CSMS?             second;
        private String            secondId   = "";

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeAStation()
        {
            directory  = TestStations.TemporaryDirectory("rights-of-peers");
            station    = TestStations.New(directory, TestStations.Offline);
            primary    = new CSMS();
            second     = new CSMS();
        }

        [TearDown]
        public async Task TakeItAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            if (primary is not null)
                await primary.DisposeAsync();

            if (second is not null)
                await second.DisposeAsync();

            station  = null;
            primary  = null;
            second   = null;

            TestStations.Remove(directory);

        }

        #endregion


        #region (private) ConnectedToBoth(Version)

        /// <summary>
        /// The station connected to the primary and to the second back end, and
        /// registered with both.
        /// </summary>
        /// <param name="RightsOfTheSecond">The rights of the second back end before the station starts - its role's preset where null.</param>
        private async Task ConnectedToBoth(String   Version,
                                           JToken?  RightsOfTheSecond   = null,
                                           String?  RoleOfTheSecond     = null)
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create($"The CSMS, OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{primary!.Port}/cs001"), "CSMS", true, null, null,
                                                              out var primaryId, out var error, OCPPVersion: Version),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create($"A second back end, OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{second!.Port}/cs001"), "CSMS", true, null, null,
                                                             out var secondConnection, out error, OCPPVersion: Version),
                        Is.True, error);

            secondId = secondConnection!;

            if (RightsOfTheSecond is not null || RoleOfTheSecond is not null)
                Assert.That(station.Connections.TryUpdatePeer(SecondPeer.Id, null, null, RoleOfTheSecond, null, RightsOfTheSecond, out error),
                            Is.True, error);

            var started = station = await TestStations.Booted(station, directory);

            Assert.That(await Within(() => started.OutboundConnections[primaryId!].StartsWith("Connected", StringComparison.Ordinal) &&
                                           started.OutboundConnections[secondId]. StartsWith("Connected", StringComparison.Ordinal) &&
                                           primary.Requests("BootNotification").Length > 0 &&
                                           second. Requests("BootNotification").Length > 0),
                        Is.True,
                        "the station did not get connected to and registered with both back ends");

            if (RoleOfTheSecond is null)
                Assert.That(started.Connections.PeerOf(secondId)?.Role, Is.EqualTo(PeerRole.Observer),
                            "the second back end is no observer");

            // Its queue is let go once it accepted the station, and only then is it told how
            // the EVSEs stand: before that, a queue this test holds would be let go again.
            if (RoleOfTheSecond is null && RightsOfTheSecond is null)
                Assert.That(await Within(() => second.Requests("StatusNotification").Length > 0), Is.True,
                            "the second back end was not told how the EVSEs stand");

        }

        #endregion

        #region (private) SecondPeer / SecondDestination

        private PeerEntry SecondPeer
            => station!.Connections.PeerOf(secondId)!;

        private NetworkingNode_Id SecondDestination
            => WWCPNode.NextHopOf(station!.Connections.Connections.Single(connection => connection.Id == secondId));

        #endregion

        #region (private static) Within(Condition)

        private static async Task<Boolean> Within(Func<Boolean> Condition)
        {

            var watch = Stopwatch.StartNew();

            while (!Condition())
            {

                if (watch.Elapsed > Patience)
                    return false;

                await Task.Delay(20);

            }

            return true;

        }

        #endregion

        #region (private) Answer(CSMS, Request, Id)

        /// <summary>
        /// What the station answers the given back end to the given request.
        /// </summary>
        private static async Task<JArray?> Answer(CSMS CSMS, String Request, String Id)
        {

            await CSMS.Ask(Request);

            return await CSMS.Sent(message => message[0].Value<Int32>() is 3 or 4 && message[1].Value<String>() == Id);

        }

        private static Boolean IsSecurityError(JArray? Answer)
            => Answer?[0]?.Value<Int32>() == 4 && Answer[2]?.Value<String>() == "SecurityError";

        #endregion

        #region (private) QueueSecurityEvent(Version, Destination) / QueueOf(Version, Destination) / HoldQueueOf(Version, Destination)

        private Task QueueSecurityEvent(String Version, NetworkingNode_Id Destination)

            => Version == "1.6"
                   ? station!.OCPPv1_6Node.QueueSecurityEventAsync(OCPPv1_6.SecurityEvent.Parse("SettingSystemTime"),   "from a test", Destination: Destination)
                   : station!.OCPPv2_1Node.QueueSecurityEventAsync(OCPPv2_1.SecurityEventType.Parse("SettingSystemTime"), "from a test", Destination: Destination);

        private IReadOnlyList<QueuedMessage> QueueOf(String Version, NetworkingNode_Id Destination)

            => Version == "1.6"
                   ? station!.OCPPv1_6Node.OfflineQueueFor(Destination).Pending
                   : station!.OCPPv2_1Node.OfflineQueueFor(Destination).Pending;

        private void HoldQueueOf(String Version, NetworkingNode_Id Destination)
        {
            if (Version == "1.6")
                station!.OCPPv1_6Node.HoldOfflineQueueFor(Destination, true);
            else
                station!.OCPPv2_1Node.HoldOfflineQueueFor(Destination, true);
        }

        #endregion


        #region AnObserver_AsksNothing(Version)

        /// <summary>
        /// An observer may not even read: what it asks is refused with a
        /// SecurityError - and the primary is answered the same request.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AnObserver_AsksNothing(String Version)
        {

            await ConnectedToBoth(Version);

            var request = Version == "1.6"
                              ? """[2,"read-1","GetConfiguration",{}]"""
                              : """[2,"read-1","GetVariables",{"getVariableData":[{"component":{"name":"ClockCtrlr"},"variable":{"name":"TimeSource"}}]}]""";

            var toTheSecond   = await Answer(second!,  request, "read-1");
            var toThePrimary  = await Answer(primary!, request, "read-1");

            Assert.Multiple(() => {
                Assert.That(IsSecurityError(toTheSecond),     Is.True,                 $"the observer was answered: {toTheSecond}");
                Assert.That(toThePrimary?[0]?.Value<Int32>(), Is.EqualTo(3),           $"the primary was not answered: {toThePrimary}");
            });

        }

        #endregion

        #region AResetOfASecondary_IsRefused_WhateverItsRights(Version)

        /// <summary>
        /// A reset is the primary's alone: refused to a secondary even where its
        /// rights would allow everything else ("*").
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AResetOfASecondary_IsRefused_WhateverItsRights(String Version)
        {

            await ConnectedToBoth(Version);

            Assert.That(station!.Connections.TryUpdatePeer(SecondPeer.Id, null, null, null, null, new JObject(new JProperty("inbound", new JArray("*")), new JProperty("outbound", new JArray("*"))), out var error),
                        Is.True, error);

            var answer = await Answer(second!,
                                      Version == "1.6"
                                          ? """[2,"reset-1","Reset",{"type":"Soft"}]"""
                                          : """[2,"reset-1","Reset",{"type":"OnIdle"}]""",
                                      "reset-1");

            Assert.That(IsSecurityError(answer), Is.True, $"the reset of a secondary was answered: {answer}");

        }

        #endregion

        #region ADataTransfer_IsAllowedForTheVendorsOfItsPeer(Version)

        /// <summary>
        /// A peer whose rights name the DataTransfer of one vendor is answered
        /// that vendor's, and refused another's with a SecurityError
        /// (Node-Connections-Concept.md, section 3.6.5, point 4).
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task ADataTransfer_IsAllowedForTheVendorsOfItsPeer(String Version)
        {

            await ConnectedToBoth(Version);

            Assert.That(station!.Connections.TryUpdatePeer(SecondPeer.Id, null, null, null, null,
                                                          new JObject(new JProperty("inbound",  new JArray("DataTransfer:com.vendor")),
                                                                      new JProperty("outbound", new JArray("*:read"))),
                                                          out var error),
                        Is.True, error);

            var itsVendor  = await Answer(second!, """[2,"data-1","DataTransfer",{"vendorId":"com.vendor","messageId":"hello","data":"x"}]""", "data-1");
            var another    = await Answer(second!, """[2,"data-2","DataTransfer",{"vendorId":"org.other","messageId":"hello","data":"x"}]""",  "data-2");

            Assert.Multiple(() => {
                Assert.That(itsVendor?[0]?.Value<Int32>(), Is.EqualTo(3),  $"the DataTransfer of its vendor was not answered: {itsVendor}");
                Assert.That(IsSecurityError(another),      Is.True,        $"the DataTransfer of another vendor was answered: {another}");
            });

        }

        #endregion

        #region WhatAPeerIsTold_IsWhatItsPresetAllows(Version, Preset, IsToldOfItsEVSEs)

        /// <summary>
        /// Outbound, per preset: once a back end accepted the station, it is
        /// told how the EVSEs stand - a StatusNotification ("state:read") - where
        /// its preset allows it, and not otherwise; the primary is told either way.
        /// </summary>
        [TestCase("2.1", "peer.observer",       true)]
        [TestCase("1.6", "peer.observer",       true)]
        [TestCase("2.1", "peer.successor",      true)]
        [TestCase("1.6", "peer.successor",      true)]
        [TestCase("2.1", "peer.energyManager",  true)]
        [TestCase("1.6", "peer.energyManager",  true)]
        [TestCase("2.1", "peer.service",        false)]
        [TestCase("1.6", "peer.service",        false)]
        public async Task WhatAPeerIsTold_IsWhatItsPresetAllows(String Version, String Preset, Boolean IsToldOfItsEVSEs)
        {

            await ConnectedToBoth(Version, new JValue(Preset));

            Assert.That(await Within(() => primary!.Requests("StatusNotification").Length > 0), Is.True,
                        "the primary was not told how the EVSEs stand");

            if (IsToldOfItsEVSEs)
                Assert.That(await Within(() => second!.Requests("StatusNotification").Length > 0), Is.True,
                            $"a back end of '{Preset}' was not told how the EVSEs stand");

            else
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                Assert.That(second!.Requests("StatusNotification"), Is.Empty,
                            $"a back end of '{Preset}' was told how the EVSEs stand");
            }

        }

        #endregion

        #region WhatAPeerMayAsk_IsWhatItsPresetAllows(Version, Preset, Allowed, Refused)

        /// <summary>
        /// Inbound, per preset: one request it may ask, answered, and one it may
        /// not, refused with a SecurityError.
        /// </summary>
        [TestCase("2.1", "peer.successor",  "GetBaseReport", "RequestStartTransaction")]
        [TestCase("1.6", "peer.successor",  "GetConfiguration", "RemoteStartTransaction")]
        [TestCase("2.1", "peer.service",    "GetBaseReport", "SetVariables")]
        [TestCase("1.6", "peer.service",    "GetConfiguration", "ChangeConfiguration")]
        [TestCase("2.1", "peer.energyManager", "GetCompositeSchedule", "GetBaseReport")]
        [TestCase("1.6", "peer.energyManager", "GetCompositeSchedule", "GetConfiguration")]
        public async Task WhatAPeerMayAsk_IsWhatItsPresetAllows(String Version, String Preset, String Allowed, String Refused)
        {

            await ConnectedToBoth(Version, new JValue(Preset));

            static String RequestOf(String Version, String Action, String Id)
                => Action switch {
                       "GetBaseReport"            => $$$"""[2,"{{{Id}}}","GetBaseReport",{"requestId":7,"reportBase":"ConfigurationInventory"}]""",
                       "GetConfiguration"         => $$$"""[2,"{{{Id}}}","GetConfiguration",{}]""",
                       "GetCompositeSchedule"     => Version == "1.6"
                                                         ? $$$"""[2,"{{{Id}}}","GetCompositeSchedule",{"connectorId":1,"duration":60}]"""
                                                         : $$$"""[2,"{{{Id}}}","GetCompositeSchedule",{"evseId":1,"duration":60}]""",
                       "RequestStartTransaction"  => $$$"""[2,"{{{Id}}}","RequestStartTransaction",{"remoteStartId":1,"idToken":{"idToken":"A","type":"ISO14443"}}]""",
                       "RemoteStartTransaction"   => $$$"""[2,"{{{Id}}}","RemoteStartTransaction",{"idTag":"A"}]""",
                       "SetVariables"             => $$$"""[2,"{{{Id}}}","SetVariables",{"setVariableData":[{"attributeValue":"x","component":{"name":"ClockCtrlr"},"variable":{"name":"TimeSource"}}]}]""",
                       "ChangeConfiguration"      => $$$"""[2,"{{{Id}}}","ChangeConfiguration",{"key":"HeartbeatInterval","value":"60"}]""",
                       _                          => throw new ArgumentException(Action)
                   };

            var allowed  = await Answer(second!, RequestOf(Version, Allowed, "allowed-1"), "allowed-1");
            var refused  = await Answer(second!, RequestOf(Version, Refused, "refused-1"), "refused-1");

            Assert.Multiple(() => {
                Assert.That(allowed,                   Is.Not.Null,  $"{Allowed} of '{Preset}' was not answered");
                Assert.That(IsSecurityError(allowed),  Is.False,     $"{Allowed} of '{Preset}' was refused: {allowed}");
                Assert.That(IsSecurityError(refused),  Is.True,      $"{Refused} of '{Preset}' was not refused: {refused}");
            });

        }

        #endregion

        #region ASuccessor_InstallsACSMSRootCA_AndNoOtherCertificate(Version)

        /// <summary>
        /// A successor installs a root CA of a CSMS - whichever, its own or not
        /// (Achim, 2026-12-02) - and no other certificate: that is the primary's.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task ASuccessor_InstallsACSMSRootCA_AndNoOtherCertificate(String Version)
        {

            await ConnectedToBoth(Version, RoleOfTheSecond: "Successor");

            var (root, other) = Version == "1.6"
                                    ? ("CentralSystemRootCertificate", "ManufacturerRootCertificate")
                                    : ("CSMSRootCertificate",          "ManufacturerRootCertificate");

            var ofACSMS   = await Answer(second!, $$$"""[2,"install-1","InstallCertificate",{"certificateType":"{{{root}}}","certificate":"-----BEGIN CERTIFICATE-----\nMA==\n-----END CERTIFICATE-----"}]""",  "install-1");
            var another   = await Answer(second!, $$$"""[2,"install-2","InstallCertificate",{"certificateType":"{{{other}}}","certificate":"-----BEGIN CERTIFICATE-----\nMA==\n-----END CERTIFICATE-----"}]""", "install-2");

            Assert.Multiple(() => {
                Assert.That(ofACSMS,                   Is.Not.Null, "the root CA of a CSMS was not answered");
                Assert.That(IsSecurityError(ofACSMS),  Is.False,    $"the root CA of a CSMS was refused: {ofACSMS}");
                Assert.That(IsSecurityError(another),  Is.True,     $"another certificate was not refused: {another}");
            });

        }

        #endregion

        #region AnEnergyManager_SetsTheExternalConstraints_AndNoProfileOfASession()

        /// <summary>
        /// An energy manager sets the external constraints of the site, and no
        /// profile of a session. OCPP 2.1 alone: OCPP 1.6 has no such purpose.
        /// </summary>
        [Test]
        public async Task AnEnergyManager_SetsTheExternalConstraints_AndNoProfileOfASession()
        {

            await ConnectedToBoth("2.1", new JValue("peer.energyManager"));

            static String ProfileOf(String Id, String Purpose)
                => $$$"""[2,"{{{Id}}}","SetChargingProfile",{"evseId":0,"chargingProfile":{"id":1,"stackLevel":0,"chargingProfilePurpose":"{{{Purpose}}}","chargingProfileKind":"Absolute","chargingSchedule":[{"id":1,"chargingRateUnit":"W","chargingSchedulePeriod":[{"startPeriod":0,"limit":11000}]}]}}]""";

            var external  = await Answer(second!, ProfileOf("profile-1", "ChargingStationExternalConstraints"), "profile-1");
            var session   = await Answer(second!, ProfileOf("profile-2", "TxProfile"),                          "profile-2");

            Assert.Multiple(() => {
                Assert.That(external,                   Is.Not.Null, "the external constraints were not answered");
                Assert.That(IsSecurityError(external),  Is.False,    $"the external constraints were refused: {external}");
                Assert.That(IsSecurityError(session),   Is.True,     $"a profile of a session was not refused: {session}");
            });

        }

        #endregion

        #region ThePageOfTheConnections_IsHandedWhatEachPeerMayDo()

        /// <summary>
        /// The connections the page is handed say, of every peer, what it may
        /// do - the profile it is held to and what the rule of the primary
        /// takes away - and which rights profiles of OCPP there are for peers
        /// (Node-Connections-Concept.md, section 3.6.6).
        /// </summary>
        [Test]
        public async Task ThePageOfTheConnections_IsHandedWhatEachPeerMayDo()
        {

            await ConnectedToBoth("2.1");

            using var http = new HttpClient(new HttpClientHandler { CookieContainer = new System.Net.CookieContainer(), UseCookies = true }) {
                                 BaseAddress = new Uri(station!.WebInterfaceURL.ToString())
                             };

            var signedIn = await http.PostAsync($"{ChargingStation.ExtAPIPath.ToString().TrimEnd('/')}/login",
                                                new FormUrlEncodedContent([
                                                    new KeyValuePair<String, String>("login",     ChargingStation.DefaultAdminUser.ToString()),
                                                    new KeyValuePair<String, String>("password",  station.GeneratedPassword!)
                                                ]));

            Assert.That(signedIn.IsSuccessStatusCode, Is.True, $"signing in answered {(Int32) signedIn.StatusCode}");

            var response     = await http.GetAsync("/api/v1/configuration/connections");
            var connections  = JObject.Parse(await response.Content.ReadAsStringAsync());

            var peers        = connections["peers"]?.OfType<JObject>().ToArray() ?? [];
            var theSecond    = peers.SingleOrDefault(peer => peer.Value<String>("id") == SecondPeer.Id);
            var thePrimary   = peers.SingleOrDefault(peer => peer.Value<String>("id") != SecondPeer.Id);
            var profiles     = connections["peerRightsProfiles"]?.Select(profile => profile.Value<String>("id")).ToArray() ?? [];

            Assert.Multiple(() => {
                Assert.That(response.IsSuccessStatusCode,                                                      Is.True);
                Assert.That(theSecond?["effectiveRights"]?.Value<String>("profile"),                            Is.EqualTo("peer.observer"));
                Assert.That(theSecond?["effectiveRights"]?["inbound"],                                          Is.Empty, "an observer asks nothing");
                Assert.That(thePrimary?["effectiveRights"]?.Value<String>("profile"),                           Is.EqualTo("full"));
                Assert.That(profiles, Is.SupersetOf(new[] { "peer.primary", "peer.successor", "peer.observer", "peer.energyManager", "peer.service", "readOnly", "support" }));
            });

        }

        #endregion

        #region AQueue_HoldsOnlyWhatItsPeerMayBeSent(Version)

        /// <summary>
        /// A peer held to the preset of a service back end is told nothing but
        /// what it asked for: a security event is not queued for it, and does
        /// not reach it.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AQueue_HoldsOnlyWhatItsPeerMayBeSent(String Version)
        {

            await ConnectedToBoth(Version);

            Assert.That(station!.Connections.TryUpdatePeer(SecondPeer.Id, null, null, null, null, new JValue("peer.service"), out var error),
                        Is.True, error);

            var destination = SecondDestination;

            HoldQueueOf(Version, destination);

            await QueueSecurityEvent(Version, destination);

            Assert.That(QueueOf(Version, destination), Is.Empty, "a security event was queued for a service back end");

        }

        #endregion

        #region ARightsChange_TakesOutOfTheQueue_WhatMayNoLongerGo(Version)

        /// <summary>
        /// What waits for an observer - a security event, which it may be told -
        /// is taken out of its queue once its rights no longer allow it, and is
        /// never sent to it.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task ARightsChange_TakesOutOfTheQueue_WhatMayNoLongerGo(String Version)
        {

            await ConnectedToBoth(Version);

            var destination = SecondDestination;

            HoldQueueOf(Version, destination);

            await QueueSecurityEvent(Version, destination);

            Assert.That(QueueOf(Version, destination), Has.Count.EqualTo(1), "the security event for the observer was not queued");

            Assert.That(station!.Connections.TryUpdatePeer(SecondPeer.Id, null, null, null, null, new JValue("peer.service"), out var error),
                        Is.True, error);

            Assert.That(await Within(() => QueueOf(Version, destination).Count == 0), Is.True,
                        "what the peer may no longer be sent stayed in its queue");

        }

        #endregion

    }

}
