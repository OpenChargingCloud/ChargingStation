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

using System.Diagnostics;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// "Accepted" is a promise. What this station does not do, it says so of:
    /// it told a back end "Accepted" to a charging limit it never looked at, to
    /// a local list it dropped, and to taking an EVSE out of service on which
    /// the next car was charged as before.
    /// </summary>
    /// <remarks>
    /// Asked over a connection to a CSMS, in JSON as a CSMS writes it.
    /// </remarks>
    [TestFixture]
    public class HonestAnswersTests
    {

        #region Data

        private const String                  card       = "04A2B3C4D5E6F7";

        private String                        directory  = "";
        private ChargingStation?              station;
        private TalkingToTheCSMSTests.CSMS?   csms;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeAStation()
        {

            var configuration = TestStations.Offline;

            configuration["evses"] = new JArray(
                                         new JObject(
                                             new JProperty("id",                 1),
                                             new JProperty("connectors",         new JArray("sType2")),
                                             new JProperty("maxPower_kW",        22.0),
                                             new JProperty("operative",          true),
                                             new JProperty("physicalReference",  "A")
                                         ),
                                         new JObject(
                                             new JProperty("id",                 2),
                                             new JProperty("connectors",         new JArray("sType2")),
                                             new JProperty("maxPower_kW",        22.0),
                                             new JProperty("operative",          false),
                                             new JProperty("physicalReference",  "B")
                                         )
                                     );

            directory  = TestStations.TemporaryDirectory("honest-answers");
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

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create($"A CSMS of OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{csms!.Port}/cs001"), "CSMS", true, null, null,
                                                              out _, out var error, OCPPVersion: Version),
                        Is.True, error);

            var started = station = await TestStations.Booted(station, directory);

            Assert.That(await Within(() => started.RegistrationJSON()[Version]?["state"]?.Value<String>() == "Accepted"), Is.True,
                        "the station did not register");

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

        #region (private) Ask(Action, Payload) / StatusOf(Answer) / OperativeOf(EVSE)

        /// <summary>
        /// What the station answers: a CALLRESULT or a CALLERROR.
        /// </summary>
        private async Task<JArray> Ask(String Action, String Payload)
        {

            var id = Guid.NewGuid().ToString();

            await csms!.Ask(new JArray(2, id, Action, JObject.Parse(Payload)).ToString(Formatting.None));

            var answer = await csms.Sent(message => message[0].Value<Int32>() is 3 or 4 &&
                                                    message[1].Value<String>() == id);

            Assert.That(answer, Is.Not.Null, $"the station did not answer {Action}");

            return answer!;

        }

        private static String? StatusOf(JArray Answer)
            => Answer[0].Value<Int32>() == 3
                   ? Answer[2]["status"]?.Value<String>()
                   : Answer[2].Value<String>();

        private Boolean? OperativeOf(Byte EVSE)
            => station!.EVSEConfigurationJSON()["evses"]!.
                   First(evse => evse["id"]!.Value<Byte>() == EVSE)["operative"]?.Value<Boolean>();

        #endregion


        #region WhatThisStationDoesNotDo_IsNotSupported_OverOCPP21()

        private const String AProfile = """
            { "id": 1, "stackLevel": 0, "chargingProfilePurpose": "TxDefaultProfile", "chargingProfileKind": "Absolute",
              "chargingSchedule": [ { "id": 1, "startSchedule": "2026-01-01T00:00:00Z", "chargingRateUnit": "W",
                                      "chargingSchedulePeriod": [ { "startPeriod": 0, "limit": 4200.0 } ] } ] }
            """;

        /// <summary>
        /// Each of these was answered "Accepted", or as if it had been done, and
        /// nothing followed. Now each says NotSupported, and why.
        /// </summary>
        [Test]
        public async Task WhatThisStationDoesNotDo_IsNotSupported_OverOCPP21()
        {

            await Connected("2.1");

            var requests = new (String Action, String Payload)[] {
                ("SetChargingProfile",           $$"""{ "evseId": 1, "chargingProfile": {{AProfile}} }"""),
                ("GetCompositeSchedule",         """{ "evseId": 1, "duration": 600 }"""),
                ("UpdateDynamicSchedule",        """{ "chargingProfileId": 1, "scheduleUpdate": { "limit": 4200.0 } }"""),
                ("UsePriorityCharging",          """{ "transactionId": "t-1", "activate": true }"""),
                ("NotifyAllowedEnergyTransfer",  """{ "transactionId": "t-1", "allowedEnergyTransfer": [ "AC_three_phase" ] }"""),
                ("AFRRSignal",                   $$"""{ "timestamp": "{{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ssZ}}", "signal": 10 }"""),
                ("SendLocalList",                """{ "versionNumber": 1, "updateType": "Full" }"""),
                ("CustomerInformation",          """{ "requestId": 1, "report": false, "clear": true, "customerIdentifier": "somebody" }"""),
                ("PublishFirmware",              """{ "location": "https://example.org/firmware.bin", "checksum": "0123456789abcdef0123456789abcdef", "requestId": 1 }"""),
                ("UnpublishFirmware",            """{ "checksum": "0123456789abcdef0123456789abcdef" }"""),
                ("CostUpdated",                  """{ "totalCost": 1.23, "transactionId": "t-1" }"""),
                ("SendFile",                     """{ "fileName": "/hello/world.txt" }"""),
                ("SwipeRFIDCard",                """{ "idToken": { "idToken": "04A2B3C4D5E6F7", "type": "ISO14443" }, "readerId": 1 }"""),
                ("TimeTravel",                   """{ "timestamp": "2030-01-01T00:00:00Z" }""")
            };

            var answers = new List<(String Action, JArray Answer)>();

            foreach (var (action, payload) in requests)
                answers.Add((action, await Ask(action, payload)));

            Assert.Multiple(() => {

                foreach (var (action, answer) in answers)
                {
                    Assert.That(StatusOf(answer),                Is.EqualTo("NotSupported"),  $"{action}: {answer.ToString(Formatting.None)}");
                    Assert.That(answer.Count > 3 ? answer[3].Value<String>() : null,
                                                                 Does.StartWith("This charging station"),  $"{action} does not say why");
                }

            });

        }

        #endregion

        #region WhatThisStationDoesNotDo_IsNotSupported_OverOCPP16()

        [Test]
        public async Task WhatThisStationDoesNotDo_IsNotSupported_OverOCPP16()
        {

            await Connected("1.6");

            var timeTravel  = await Ask("TimeTravel",          """{ "timestamp": "2030-01-01T00:00:00Z" }""");
            var profile     = await Ask("SetChargingProfile",  """
                                                               { "connectorId": 1, "csChargingProfiles": { "chargingProfileId": 1, "stackLevel": 0, "chargingProfilePurpose": "TxDefaultProfile",
                                                                 "chargingProfileKind": "Absolute", "chargingSchedule": { "chargingRateUnit": "W", "chargingSchedulePeriod": [ { "startPeriod": 0, "limit": 4200.0 } ] } } }
                                                               """);
            var clearCache  = await Ask("ClearCache",          "{}");

            Assert.Multiple(() => {
                Assert.That(StatusOf(timeTravel),  Is.EqualTo("NotSupported"),     timeTravel.ToString(Formatting.None));
                Assert.That(StatusOf(profile),     Is.Not.EqualTo("Accepted"),     profile.   ToString(Formatting.None));
                Assert.That(StatusOf(clearCache),  Is.Not.EqualTo("Accepted"),     clearCache.ToString(Formatting.None));
            });

        }

        #endregion

        #region WhatThereIsNoneOf_IsSaidToBeNone()

        /// <summary>
        /// Where OCPP has a word for there being none, that is the answer: no
        /// charging profile to report or to clear, no cache, no local list.
        /// </summary>
        [Test]
        public async Task WhatThereIsNoneOf_IsSaidToBeNone()
        {

            await Connected("2.1");

            var profiles  = await Ask("GetChargingProfiles",   """{ "requestId": 1, "evseId": 1, "chargingProfile": { "stackLevel": 0 } }""");
            var cleared   = await Ask("ClearChargingProfile",  """{ "chargingProfileId": 1 }""");
            var cache     = await Ask("ClearCache",            "{}");
            var list      = await Ask("GetLocalListVersion",   "{}");
            var reset     = await Ask("Reset",                 """{ "type": "OnIdle", "evseId": 1 }""");

            Assert.Multiple(() => {
                Assert.That(StatusOf(profiles),                         Is.EqualTo("NoProfiles"),  profiles.ToString(Formatting.None));
                Assert.That(StatusOf(cleared),                          Is.EqualTo("Unknown"),     cleared. ToString(Formatting.None));
                Assert.That(StatusOf(cache),                            Is.EqualTo("Rejected"),    cache.   ToString(Formatting.None));
                Assert.That(list[2]["versionNumber"]?.Value<Int32>(),   Is.Zero,                   list.    ToString(Formatting.None));
                Assert.That(StatusOf(reset),                            Is.EqualTo("Rejected"),    "one EVSE alone cannot be restarted");
            });

        }

        #endregion

        #region AChangeAvailability_IsAcceptedOnlyWhereItIsSoAlready(Version)

        /// <summary>
        /// EVSE 1 is in service, EVSE 2 is not, and OCPP changes neither: what is
        /// so already is accepted, and everything else rejected - rather than
        /// accepted, and the EVSE left as it was.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AChangeAvailability_IsAcceptedOnlyWhereItIsSoAlready(String Version)
        {

            await Connected(Version);

            async Task<String?> Change(Byte EVSE, String To)
                => StatusOf(await Ask("ChangeAvailability",
                                      Version == "1.6"
                                          ? $$"""{ "connectorId": {{EVSE}}, "type": "{{To}}" }"""
                                          : EVSE == 0
                                                ? $$"""{ "operationalStatus": "{{To}}" }"""
                                                : $$"""{ "operationalStatus": "{{To}}", "evse": { "id": {{EVSE}} } }"""));

            var inServiceAlready     = await Change(1, "Operative");
            var outOfServiceAlready  = await Change(2, "Inoperative");
            var outOfService         = await Change(1, "Inoperative");
            var intoService          = await Change(2, "Operative");
            var allOfThem            = await Change(0, "Inoperative");
            var noSuchEVSE           = await Change(9, "Operative");

            Assert.Multiple(() => {

                Assert.That(inServiceAlready,     Is.EqualTo("Accepted"));
                Assert.That(outOfServiceAlready,  Is.EqualTo("Accepted"));
                Assert.That(outOfService,         Is.EqualTo("Rejected"));
                Assert.That(intoService,          Is.EqualTo("Rejected"));
                Assert.That(allOfThem,            Is.EqualTo("Rejected"));
                Assert.That(noSuchEVSE,           Is.EqualTo("Rejected"));

                Assert.That(OperativeOf(1),       Is.True);
                Assert.That(OperativeOf(2),       Is.False);

            });

        }

        #endregion

        #region ATransaction_IsOngoingWhileItCharges_AndNotAfterwards()

        [Test]
        public async Task ATransaction_IsOngoingWhileItCharges_AndNotAfterwards()
        {

            await Connected("2.1");

            Assert.That(station!.TryStartLocally(1, card, out _, out _, out var error), Is.True, error);

            var id        = station.Transactions.RunningAt(1)!.Id;
            var payload   = new JObject(new JProperty("transactionId", id)).ToString();

            var charging  = await Ask("GetTransactionStatus", payload);

            Assert.That(station.TryStopSession(1, out _, out error), Is.True, error);

            var stopped   = await Ask("GetTransactionStatus", payload);
            var unknown   = await Ask("GetTransactionStatus", """{ "transactionId": "nobody-heard-of-it" }""");
            var none      = await Ask("GetTransactionStatus", "{}");

            Assert.Multiple(() => {

                Assert.That(charging[2]["ongoingIndicator"]?.Value<Boolean>(),  Is.True,   charging.ToString(Formatting.None));
                Assert.That(stopped [2]["ongoingIndicator"]?.Value<Boolean>(),  Is.False,  stopped. ToString(Formatting.None));

                Assert.That(unknown [2]["ongoingIndicator"]?.Value<Boolean>(),  Is.False,  unknown. ToString(Formatting.None));
                Assert.That(unknown [2]["messagesInQueue"]?. Value<Boolean>(),  Is.False,  unknown. ToString(Formatting.None));

                Assert.That(none    [2]["ongoingIndicator"],                    Is.Null,   none.    ToString(Formatting.None));

            });

        }

        #endregion

    }

}
