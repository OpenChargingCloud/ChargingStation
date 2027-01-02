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

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using cloud.charging.open.ChargingStation.EVSEs;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A back end takes this station, or one of its EVSEs, out of service and
    /// into it again: it is so, it stays so across a restart, a car that is
    /// charging charges to the end - and the connection the request came over
    /// stays up.
    /// </summary>
    /// <remarks>
    /// Asked over a connection to a CSMS, in JSON as a CSMS writes it. EVSE 1
    /// and EVSE 2 are in service, with one connector each; EVSE 3 has two.
    /// </remarks>
    [TestFixture]
    public class ChangeAvailabilityTests
    {

        #region Data

        private const String                  card       = "04A2B3C4D5E6F7";

        private String                        directory  = "";
        private ChargingStation?              station;
        private TalkingToTheCSMSTests.CSMS?   csms;
        private String                        version    = "";

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeAStation()
        {

            static JObject EVSE(Byte Id, String Label, params String[] Connectors)
                => new (
                       new JProperty("id",                 Id),
                       new JProperty("connectors",         new JArray(Connectors)),
                       new JProperty("maxPower_kW",        22.0),
                       new JProperty("operative",          true),
                       new JProperty("physicalReference",  Label)
                   );

            var configuration = TestStations.Offline;

            configuration["evses"] = new JArray(
                                         EVSE(1, "A", "sType2"),
                                         EVSE(2, "B", "sType2"),
                                         EVSE(3, "C", "sType2", "cCCS2")
                                     );

            directory  = TestStations.TemporaryDirectory("change-availability");
            station    = TestStations.New(directory, configuration);
            csms       = new TalkingToTheCSMSTests.CSMS();

        }

        [TearDown]
        public async Task TakeItAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            if (csms is not null)
                await csms.DisposeAsync();

            station  = null;
            csms     = null;

            TestStations.Remove(directory);

        }

        #endregion


        #region (private) Connected(Version) / Within(Condition)

        private async Task Connected(String Version)
        {

            version = Version;

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create($"A CSMS of OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{csms!.Port}/cs001"), "CSMS", true, null, null,
                                                              out _, out var error, OCPPVersion: Version),
                        Is.True, error);

            var started = station = await TestStations.Booted(station, directory);

            Assert.That(await Within(() => started.RegistrationJSON()[Version]?["state"]?.Value<String>() == "Accepted"), Is.True,
                        "the station did not register");

            // How the EVSEs stand is told once it is accepted: over before a
            // test looks for what is told after its own request.
            Assert.That(await Within(() => LastStatusOf(3) is not null), Is.True, "the back end was not told how the EVSEs stand");

        }

        private static async Task<Boolean> Within(Func<Boolean> Condition)
        {

            var watch = Stopwatch.StartNew();

            while (!Condition())
            {

                if (watch.Elapsed > TalkingToTheCSMSTests.Patience)
                    return false;

                await Task.Delay(20);

            }

            return true;

        }

        #endregion

        #region (private) Ask(Action, Payload) / Change(EVSE, To, Connector = null)

        /// <summary>
        /// What the station answers: a CALLRESULT or a CALLERROR.
        /// </summary>
        private async Task<JArray> Ask(String Action, JObject Payload)
        {

            var id = Guid.NewGuid().ToString();

            await csms!.Ask(new JArray(2, id, Action, Payload).ToString(Formatting.None));

            var answer = await csms.Sent(message => message[0].Value<Int32>() is 3 or 4 &&
                                                    message[1].Value<String>() == id);

            Assert.That(answer, Is.Not.Null, $"the station did not answer {Action}");

            return answer!;

        }

        /// <summary>
        /// A ChangeAvailability in the words of the version the station is
        /// connected with; EVSE 0 is the station as a whole.
        /// </summary>
        private async Task<JObject> AnswerTo(Byte EVSE, String To, Byte? Connector = null)
        {

            var answer = await Ask("ChangeAvailability",
                                   version == "1.6"
                                       ? new JObject(new JProperty("connectorId", EVSE), new JProperty("type", To))
                                       : EVSE == 0
                                             ? new JObject(new JProperty("operationalStatus", To))
                                             : new JObject(new JProperty("operationalStatus", To),
                                                           new JProperty("evse", Connector.HasValue
                                                                                     ? new JObject(new JProperty("id", EVSE), new JProperty("connectorId", Connector.Value))
                                                                                     : new JObject(new JProperty("id", EVSE)))));

            Assert.That(answer[0].Value<Int32>(), Is.EqualTo(3), answer.ToString(Formatting.None));

            return (JObject) answer[2];

        }

        private async Task<String?> Change(Byte EVSE, String To, Byte? Connector = null)
            => (await AnswerTo(EVSE, To, Connector))["status"]?.Value<String>();

        #endregion

        #region (private) StateOf(EVSE) / LastStatusOf(EVSE) / Told(EVSE, Status) / Switches() / SwitchesInTheFile()

        /// <summary>
        /// How an EVSE stands, as the page and the display say it.
        /// </summary>
        private String? StateOf(Byte EVSE)
            => station!.EVSEsStatusJSON()["evses"]!.
                   First(evse => evse["id"]!.Value<Byte>() == EVSE)["status"]?.Value<String>();

        /// <summary>
        /// What the back end was last told of an EVSE.
        /// </summary>
        private String? LastStatusOf(Byte EVSE)
            => csms!.Requests("StatusNotification").
                   Select    (request => request[3]).
                   LastOrDefault(status => status[version == "1.6" ? "connectorId" : "evseId"]?.Value<Byte>() == EVSE)
                   ?[version == "1.6" ? "status" : "connectorStatus"]?.Value<String>();

        private Task<Boolean> Told(Byte EVSE, String Status)
            => Within(() => LastStatusOf(EVSE) == Status);

        /// <summary>
        /// The switch of the station and those of its EVSEs.
        /// </summary>
        private static Boolean[] Switches(JObject Configuration)
            => [ Configuration["operative"]?.Value<Boolean>() ?? Configuration["availability"]?["operative"]?.Value<Boolean>() ?? true,
                 .. Configuration["evses"]!.Select(evse => evse["operative"]?.Value<Boolean>() ?? true) ];

        private Boolean[] Switches()
            => Switches(station!.EVSEConfigurationJSON());

        private Boolean[] SwitchesInTheFile()
            => Switches(JObject.Parse(File.ReadAllText(station!.ConfigFile.Path)));

        #endregion


        #region AnEVSE_GoesOutOfService_AndIntoItAgain_OverTheSameConnection(Version)

        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AnEVSE_GoesOutOfService_AndIntoItAgain_OverTheSameConnection(String Version)
        {

            await Connected(Version);

            var node16       = station!.OCPPv1_6Node;
            var node21       = station. OCPPv2_1Node;

            var outOfService = await Change(1, "Inoperative");
            var stateOut     = StateOf(1);
            var other        = StateOf(2);
            var inTheFile    = SwitchesInTheFile();
            var toldOut      = await Told(1, "Unavailable");

            var starts       = station.TryStartLocally(1, card, out _, out _, out var why);

            var again        = await Change(1, "Inoperative");
            var intoService  = await Change(1, "Operative");
            var stateIn      = StateOf(1);
            var toldIn       = await Told(1, "Available");

            var startsAgain  = station.TryStartLocally(1, card, out _, out _, out var whyNot);

            Assert.Multiple(() => {

                Assert.That(outOfService,            Is.EqualTo("Accepted"));
                Assert.That(stateOut,                Is.EqualTo("inoperative"));
                Assert.That(other,                   Is.EqualTo("available"));
                Assert.That(inTheFile,               Is.EqualTo(new[] { true, false, true, true }), "it is not written down");
                Assert.That(toldOut,                 Is.True,  "the back end was not told that it is Unavailable");

                Assert.That(starts,                  Is.False, "somebody could charge at an EVSE out of service");
                Assert.That(why,                     Does.Contain("out of service"));

                Assert.That(again,                   Is.EqualTo("Accepted"), "asked for what is so already");
                Assert.That(intoService,             Is.EqualTo("Accepted"));
                Assert.That(stateIn,                 Is.EqualTo("available"));
                Assert.That(toldIn,                  Is.True,  "the back end was not told that it is Available");
                Assert.That(startsAgain,             Is.True,  whyNot);

                Assert.That(csms!.Accepted,          Is.EqualTo(1), "the connection was made anew");
                Assert.That(station.OCPPv1_6Node,    Is.SameAs(node16));
                Assert.That(station.OCPPv2_1Node,    Is.SameAs(node21));

            });

        }

        #endregion

        #region WhileSomebodyCharges_ItIsScheduled_AndSoAtTheEnd(Version, EVSE)

        /// <summary>
        /// Of the one EVSE, and of the station as a whole.
        /// </summary>
        [TestCase("2.1", 1)]
        [TestCase("2.1", 0)]
        [TestCase("1.6", 1)]
        [TestCase("1.6", 0)]
        public async Task WhileSomebodyCharges_ItIsScheduled_AndSoAtTheEnd(String Version, Byte EVSE)
        {

            await Connected(Version);

            Assert.That(station!.TryStartLocally(1, card, out _, out _, out var error), Is.True, error);
            Assert.That(await Within(() => LastStatusOf(1) is "Occupied" or "Charging"), Is.True, "the back end was not told of the session");

            var scheduled  = await Change(EVSE, "Inoperative");
            var again      = await Change(EVSE, "Inoperative");
            var during     = StateOf(1);
            var other      = StateOf(2);
            var charging   = station.Transactions.RunningAt(1) is not null;
            var toldEarly  = LastStatusOf(1) == "Unavailable";

            Assert.That(station.TryStopSession(1, out _, out error), Is.True, error);

            var after      = StateOf(1);
            var told       = await Told(1, "Unavailable");

            Assert.Multiple(() => {
                Assert.That(scheduled,   Is.EqualTo("Scheduled"));
                Assert.That(again,       Is.EqualTo("Scheduled"), "asked again before the end");
                Assert.That(during,      Is.EqualTo("occupied"));
                Assert.That(other,       Is.EqualTo(EVSE == 0 ? "inoperative" : "available"));
                Assert.That(charging,    Is.True,   "the session was ended");
                Assert.That(toldEarly,   Is.False,  "it was said to be Unavailable while somebody charges");
                Assert.That(after,       Is.EqualTo("inoperative"));
                Assert.That(told,        Is.True,   "the back end was not told that it is Unavailable");
            });

        }

        #endregion

        #region AScheduledChange_IsTakenBack(Version)

        /// <summary>
        /// Into service again before the session ended: it stays there.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AScheduledChange_IsTakenBack(String Version)
        {

            await Connected(Version);

            Assert.That(station!.TryStartLocally(1, card, out _, out _, out var error), Is.True, error);

            var scheduled  = await Change(1, "Inoperative");
            var takenBack  = await Change(1, "Operative");

            Assert.That(station.TryStopSession(1, out _, out error), Is.True, error);

            Assert.Multiple(() => {
                Assert.That(scheduled,   Is.EqualTo("Scheduled"));
                Assert.That(takenBack,   Is.EqualTo("Accepted"));
                Assert.That(StateOf(1),  Is.EqualTo("available"));
            });

        }

        #endregion

        #region TheStationIntoServiceAgain_LeavesAnEVSEUnderRepairAsItIs()

        /// <summary>
        /// OCPP 2.1 keeps what the station and what an EVSE was set to apart.
        /// </summary>
        [Test]
        public async Task TheStationIntoServiceAgain_LeavesAnEVSEUnderRepairAsItIs()
        {

            await Connected("2.1");

            var repair       = await Change(2, "Inoperative");
            var closed       = await Change(0, "Inoperative");
            var statesOut    = new[] { StateOf(1), StateOf(2), StateOf(3) };
            var switchesOut  = Switches();
            var fileOut      = SwitchesInTheFile();
            var toldOut      = await Told(1, "Unavailable") && await Told(3, "Unavailable");

            // Its own switch is turned, and it stays out of service with the station.
            var evse1Alone   = await Change(1, "Operative");
            var state1       = StateOf(1);

            var opened       = await Change(0, "Operative");
            var statesIn     = new[] { StateOf(1), StateOf(2), StateOf(3) };
            var toldIn       = await Told(1, "Available") && await Told(3, "Available");

            Assert.Multiple(() => {

                Assert.That(repair,           Is.EqualTo("Accepted"));
                Assert.That(closed,           Is.EqualTo("Accepted"));
                Assert.That(statesOut,        Is.All.EqualTo("inoperative"));
                Assert.That(switchesOut,      Is.EqualTo(new[] { false, true, false, true }));
                Assert.That(fileOut,          Is.EqualTo(switchesOut));
                Assert.That(toldOut,          Is.True);

                Assert.That(evse1Alone,       Is.EqualTo("Accepted"));
                Assert.That(state1,           Is.EqualTo("inoperative"));

                Assert.That(opened,           Is.EqualTo("Accepted"));
                Assert.That(statesIn,         Is.EqualTo(new[] { "available", "inoperative", "available" }));
                Assert.That(toldIn,           Is.True);
                Assert.That(LastStatusOf(2),  Is.EqualTo("Unavailable"));

            });

        }

        #endregion

        #region Connector0OfOCPP16_IsTheChargePointAndAllItsConnectors()

        [Test]
        public async Task Connector0OfOCPP16_IsTheChargePointAndAllItsConnectors()
        {

            await Connected("1.6");

            var repair       = await Change(2, "Inoperative");
            var closed       = await Change(0, "Inoperative");
            var switchesOut  = Switches();

            var opened       = await Change(0, "Operative");
            var switchesIn   = Switches();

            Assert.Multiple(() => {
                Assert.That(repair,       Is.EqualTo("Accepted"));
                Assert.That(closed,       Is.EqualTo("Accepted"));
                Assert.That(switchesOut,  Is.All.False);
                Assert.That(opened,       Is.EqualTo("Accepted"));
                Assert.That(switchesIn,   Is.All.True);
                Assert.That(StateOf(2),   Is.EqualTo("available"));
            });

        }

        #endregion

        #region AConnector_IsItsEVSE_WhereItIsTheOnlyOne()

        /// <summary>
        /// Of several connectors none is out of service by itself, and what is
        /// not there is not either; each with the reason OCPP 2.1 has a code for.
        /// </summary>
        [Test]
        public async Task AConnector_IsItsEVSE_WhereItIsTheOnlyOne()
        {

            await Connected("2.1");

            var only             = await AnswerTo(1, "Inoperative", 1);
            var oneOfTwo         = await AnswerTo(3, "Inoperative", 2);
            var oneOfTwoAlready  = await AnswerTo(3, "Operative",   2);
            var noSuchConnector  = await AnswerTo(1, "Inoperative", 2);
            var noSuchEVSE       = await AnswerTo(9, "Inoperative");

            static String? Reason(JObject Answer)
                => Answer["statusInfo"]?["reasonCode"]?.Value<String>();

            static String? Status(JObject Answer)
                => Answer["status"]?.Value<String>();

            Assert.Multiple(() => {

                Assert.That(Status(only),             Is.EqualTo("Accepted"));
                Assert.That(Status(oneOfTwo),         Is.EqualTo("Rejected"));
                Assert.That(Reason(oneOfTwo),         Is.EqualTo("UnsupportedRequest"));
                Assert.That(Status(oneOfTwoAlready),  Is.EqualTo("Accepted"));
                Assert.That(Status(noSuchConnector),  Is.EqualTo("Rejected"));
                Assert.That(Reason(noSuchConnector),  Is.EqualTo("UnknownConnectorId"));
                Assert.That(Status(noSuchEVSE),       Is.EqualTo("Rejected"));
                Assert.That(Reason(noSuchEVSE),       Is.EqualTo("UnknownEvse"));

                Assert.That(Switches(),               Is.EqualTo(new[] { true, false, true, true }));

            });

        }

        #endregion

        #region AnEVSEThatIsNotThere_IsRejected_OverOCPP16()

        [Test]
        public async Task AnEVSEThatIsNotThere_IsRejected_OverOCPP16()
        {

            await Connected("1.6");

            Assert.That(await Change(9, "Inoperative"),  Is.EqualTo("Rejected"));
            Assert.That(Switches(),                      Is.All.True);

        }

        #endregion

        #region WhatIsOutOfService_StaysSo_AcrossARestart()

        [Test]
        public async Task WhatIsOutOfService_StaysSo_AcrossARestart()
        {

            await Connected("2.1");

            Assert.That(await Change(2, "Inoperative"),  Is.EqualTo("Accepted"));
            Assert.That(await Change(0, "Inoperative"),  Is.EqualTo("Accepted"));

            await station!.DisposeAsync();

            station = TestStations.New(directory);

            Assert.Multiple(() => {
                Assert.That(Switches(),                                Is.EqualTo(new[] { false, true, false, true }));
                Assert.That(StateOf(1),                                Is.EqualTo("inoperative"));
                Assert.That(station.OCPPv2_1Node.AdminStatus.ToString(), Is.EqualTo("Inoperative"), "the new OCPP node was not told");
            });

        }

        #endregion

        #region AChangeThatCannotBeWrittenDown_IsRejected(EVSE)

        /// <summary>
        /// It would be undone by the next restart, so it is not done.
        /// </summary>
        [TestCase(1)]
        [TestCase(0)]
        public async Task AChangeThatCannotBeWrittenDown_IsRejected(Byte EVSE)
        {

            await Connected("2.1");

            Directory.CreateDirectory(station!.ConfigFile.Path + ".tmp");

            var answer = await AnswerTo(EVSE, "Inoperative");

            Assert.Multiple(() => {
                Assert.That(answer["status"]?.Value<String>(),                     Is.EqualTo("Rejected"));
                Assert.That(answer["statusInfo"]?["reasonCode"]?.Value<String>(),  Is.EqualTo("InternalError"));
                Assert.That(Switches(),                                            Is.All.True);
                Assert.That(StateOf(1),                                            Is.EqualTo("available"));
            });

        }

        #endregion

        #region WhatWasHeld_IsLetGoOf_AndNothingNewIsHeld()

        [Test]
        public async Task WhatWasHeld_IsLetGoOf_AndNothingNewIsHeld()
        {

            await Connected("2.1");

            async Task<String?> Reserve(Int32 Id, Byte? EVSE)
            {

                var request = new JObject(
                                  new JProperty("id",              Id),
                                  new JProperty("expiryDateTime",  DateTimeOffset.UtcNow.AddHours(1).ToString("o")),
                                  new JProperty("idToken",         new JObject(
                                                                       new JProperty("idToken",  card),
                                                                       new JProperty("type",     "ISO14443")
                                                                   ))
                              );

                if (EVSE.HasValue)
                    request.Add("evseId", EVSE.Value);

                return (await Ask("ReserveNow", request))[2]["status"]?.Value<String>();

            }

            var first       = await Reserve(1, 1);
            var second      = await Reserve(2, 2);
            var outOf1      = await Change(1, "Inoperative");
            var left        = station!.Reservations.Select(reservation => reservation.Id.Value.ToString()).ToArray();
            var refused     = await Reserve(3, 1);

            var closed      = await Change(0, "Inoperative");
            var leftClosed  = station.Reservations.Count();
            var anywhere    = await Reserve(4, null);

            Assert.Multiple(() => {
                Assert.That(first,       Is.EqualTo("Accepted"));
                Assert.That(second,      Is.EqualTo("Accepted"));
                Assert.That(outOf1,      Is.EqualTo("Accepted"));
                Assert.That(left,        Is.EqualTo(new[] { "2" }));
                Assert.That(refused,     Is.EqualTo("Unavailable"));
                Assert.That(closed,      Is.EqualTo("Accepted"));
                Assert.That(leftClosed,  Is.Zero);
                Assert.That(anywhere,    Is.EqualTo("Unavailable"));
            });

        }

        #endregion

        #region (private) ListWith(Change)

        /// <summary>
        /// What the page of the EVSEs sends once somebody changed EVSE 1 on it.
        /// </summary>
        private JObject ListWith(Action<JObject> Change)
        {

            var evses = new JArray(station!.EVSEs.Select(evse => evse.ToJSON()));

            Change((JObject) evses[0]);

            return new JObject(new JProperty("evses", evses));

        }

        #endregion

        #region ThePage_TurnsTheSwitchOfAnEVSE_WithoutHangingUp(Version)

        /// <summary>
        /// As a back end's own request does: also while somebody is charging.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task ThePage_TurnsTheSwitchOfAnEVSE_WithoutHangingUp(String Version)
        {

            await Connected(Version);

            var node16    = station!.OCPPv1_6Node;
            var node21    = station. OCPPv2_1Node;

            Assert.That(station.TryStartLocally(1, card, out _, out _, out var error), Is.True, error);

            var out1      = station.TryUpdateEVSEConfiguration(ListWith(evse => evse["operative"] = false),  _ => true,  out var change,  out error,    out _);
            var during    = StateOf(1);
            var charging  = station.Transactions.RunningAt(1) is not null;
            var inTheFile = SwitchesInTheFile();

            Assert.That(station.TryStopSession(1, out _, out var notStopped), Is.True, notStopped);

            var toldOut   = await Told(1, "Unavailable");

            var in1       = station.TryUpdateEVSEConfiguration(ListWith(evse => evse["operative"] = true),   _ => true,  out _,           out var why,  out _);
            var toldIn    = await Told(1, "Available");

            Assert.Multiple(() => {
                Assert.That(out1,                  Is.True,  error);
                Assert.That(change,                Is.EqualTo(EVSEChange.Availability));
                Assert.That(during,                Is.EqualTo("occupied"));
                Assert.That(charging,              Is.True,  "the session was ended");
                Assert.That(inTheFile,             Is.EqualTo(new[] { true, false, true, true }));
                Assert.That(toldOut,               Is.True,  "the back end was not told that it is Unavailable");
                Assert.That(in1,                   Is.True,  why);
                Assert.That(toldIn,                Is.True,  "the back end was not told that it is Available");
                Assert.That(csms!.Accepted,        Is.EqualTo(1), "the connection was made anew");
                Assert.That(station.OCPPv1_6Node,  Is.SameAs(node16));
                Assert.That(station.OCPPv2_1Node,  Is.SameAs(node21));
            });

        }

        #endregion

        #region ASwitchTurnedWithMoreThanThat_IsToldToTheNodesBuiltAnew()

        /// <summary>
        /// The nodes are told what an EVSE may deliver when they are built, and
        /// what is in service with it.
        /// </summary>
        [Test]
        public void ASwitchTurnedWithMoreThanThat_IsToldToTheNodesBuiltAnew()
        {

            var node21   = station!.OCPPv2_1Node;

            var list     = ListWith(evse => { evse["operative"] = false; evse["maxPower_kW"] = 23.0; });
            list["operative"] = false;

            var done     = station.TryUpdateEVSEConfiguration(list, _ => true, out var change, out var error, out _);

            Assert.That(station.OCPPv2_1Node.TryGetEVSE(OCPPv2_1.EVSE_Id.Parse(1), out var evse1), Is.True);

            Assert.Multiple(() => {
                Assert.That(done,                                         Is.True,  error);
                Assert.That(change,                                       Is.EqualTo(EVSEChange.Availability | EVSEChange.PowerLimits));
                Assert.That(station.OCPPv2_1Node,                         Is.Not.SameAs(node21), "the nodes were not built anew");
                Assert.That(station.OCPPv2_1Node.AdminStatus.ToString(),  Is.EqualTo("Inoperative"));
                Assert.That(evse1!.AdminStatus.ToString(),                Is.EqualTo("Inoperative"));
                Assert.That(Switches(),                                   Is.EqualTo(new[] { false, false, true, true }));
                Assert.That(SwitchesInTheFile(),                          Is.EqualTo(Switches()));
            });

        }

        #endregion

        #region ThePage_TurnsTheSwitchOfTheStation_WithoutHangingUp()

        /// <summary>
        /// What a back end took out of service somebody at the station can take
        /// into it again - with the right to change what is in service, and no
        /// other.
        /// </summary>
        [Test]
        public async Task ThePage_TurnsTheSwitchOfTheStation_WithoutHangingUp()
        {

            await Connected("2.1");

            Assert.That(await Change(0, "Inoperative"), Is.EqualTo("Accepted"));

            JObject List(JToken? Operative)
            {

                var list = new JObject(new JProperty("evses", new JArray(station!.EVSEs.Select(evse => evse.ToJSON()))));

                if (Operative is not null)
                    list["operative"] = Operative;

                return list;

            }

            var unsaid        = station!.TryUpdateEVSEConfiguration(List(null),   _ => true,  out var nothing,  out _,       out _);
            var stillOut      = !Switches()[0];

            var notAllowed    = station. TryUpdateEVSEConfiguration(List(true),   _ => false, out var asked,    out _,       out var forbidden);
            var stillOutThen  = !Switches()[0];

            var nonsense      = station. TryUpdateEVSEConfiguration(List("yes"),  _ => true,  out _,            out var why, out _);

            var done          = station. TryUpdateEVSEConfiguration(List(true),   _ => true,  out var change,   out var error, out _);

            Assert.Multiple(() => {

                Assert.That(unsaid,          Is.True);
                Assert.That(nothing,         Is.EqualTo(EVSEChange.None));
                Assert.That(stillOut,        Is.True,   "a list that says nothing of the station turned its switch");

                Assert.That(notAllowed,      Is.False);
                Assert.That(forbidden,       Is.True);
                Assert.That(asked,           Is.EqualTo(EVSEChange.Availability));
                Assert.That(stillOutThen,    Is.True);

                Assert.That(nonsense,        Is.False);
                Assert.That(why,             Does.Contain("operative"));

                Assert.That(done,            Is.True,   error);
                Assert.That(change,          Is.EqualTo(EVSEChange.Availability));
                Assert.That(StateOf(1),      Is.EqualTo("available"));
                Assert.That(csms!.Accepted,  Is.EqualTo(1), "the connection was made anew");

            });

        }

        #endregion

    }

}
