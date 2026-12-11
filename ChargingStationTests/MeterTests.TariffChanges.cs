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

using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.WWCP.NetworkingNode;

using cloud.charging.open.ChargingStation.Meters;

using I18NString  = org.GraphDefined.Vanaheimr.Illias.I18NString;
using URL         = org.GraphDefined.Vanaheimr.Hermod.HTTP.URL;
using CSMS        = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;
using OCPPv2_1    = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A reading the meter signs where the price of energy changes during a
    /// charge (ChargingStation.TariffChanges.cs): the meter told the moment
    /// ahead of it, the reading read back after it, the CSMS told with a
    /// TransactionEvent TariffChanged - and a meter that cannot said in the
    /// log, the CSMS told all the same.
    /// </summary>
    public partial class MeterTests
    {

        #region (private) PricesChangeAfter(Seconds)

        /// <summary>
        /// The default tariff of EVSE 1: 0.30 per kWh for the first seconds of
        /// a charge, 0.50 after.
        /// </summary>
        private void PricesChangeAfter(Int32 Seconds)
        {

            var answer = Station.SetDefaultTariff(new OCPPv2_1.CSMS.SetDefaultTariffRequest(
                                                      SourceRouting.To(Station.OCPPv2_1Node.Id),
                                                      OCPPv2_1.EVSE_Id.Parse(1),
                                                      ByTheDuration(Seconds)
                                                  ));

            Assert.That(answer.Status.ToString(), Is.EqualTo("Accepted"), answer.StatusInfo?.ToString());

        }

        private static OCPPv2_1.Tariff ByTheDuration(Int32 Seconds)

            => new (
                   Id:        OCPPv2_1.Tariff_Id.Parse("CHANGES"),
                   Currency:  Currency.EUR,
                   Energy:    new OCPPv2_1.TariffEnergy([
                                  new OCPPv2_1.TariffEnergyPrice(0.30m, Conditions: new OCPPv2_1.TariffConditions(MaxTime: TimeSpan.FromSeconds(Seconds))),
                                  new OCPPv2_1.TariffEnergyPrice(0.50m)
                              ])
               );

        private static OCPPv2_1.Tariff DayAndNight()

            => new (
                   Id:        OCPPv2_1.Tariff_Id.Parse("DAYNIGHT"),
                   Currency:  Currency.EUR,
                   Energy:    new OCPPv2_1.TariffEnergy([
                                  new OCPPv2_1.TariffEnergyPrice(0.30m, Conditions: new OCPPv2_1.TariffConditions(StartTimeOfDay: new TimeOnly(22, 0), EndTimeOfDay: new TimeOnly(6, 0))),
                                  new OCPPv2_1.TariffEnergyPrice(0.50m)
                              ])
               );

        private async Task<CSMS> ConnectedOverOCPP21(CSMS CSMS)
        {

            Assert.That(Station.Connections.TryAddConnection(I18NString.Create("A CSMS of OCPP 2.1"), URL.Parse($"ws://127.0.0.1:{CSMS.Port}/cs001"), "CSMS", true, null, null,
                                                             out var connection, out var error, OCPPVersion: "2.1"),
                        Is.True, error);

            _ = Station.SendBootNotifications();

            await Until(() => Station.RegistrationJSON()["2.1"]?["state"]?.Value<String>() == "Accepted",
                        () => $"the station did not register: {Station.OutboundConnections.GetValueOrDefault(connection!)}");

            return CSMS;

        }

        private static JObject? TariffChanged(CSMS CSMS)

            => CSMS.Requests("TransactionEvent").
                    Select(request => request[3] as JObject).
                    FirstOrDefault(request => request?.Value<String>("triggerReason") == "TariffChanged");

        #endregion


        #region TheNextChangeOfThePriceOfEnergy_IsFoundToTheSecond()

        /// <summary>
        /// Where the price of energy changes next: at 22:00 local time by the
        /// clock, and as many seconds after the start as a condition of the
        /// duration says - none where it does not change any more.
        /// </summary>
        [Test]
        public void TheNextChangeOfThePriceOfEnergy_IsFoundToTheSecond()
        {

            var offset   = Station.InLocalTime(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)).Offset;
            var evening  = new DateTimeOffset(2026, 12, 10, 21, 58, 30, offset);

            var started  = new DateTimeOffset(2026, 12, 10, 10, 0, 0, 250, TimeSpan.Zero);

            Assert.Multiple(() => {
                Assert.That(Station.NextEnergyPriceChange(DayAndNight(),     evening,  evening),                  Is.EqualTo(new DateTimeOffset(2026, 12, 10, 22, 0, 0, offset)));
                Assert.That(Station.NextEnergyPriceChange(DayAndNight(),     evening,  evening.AddMinutes(5)),    Is.EqualTo(new DateTimeOffset(2026, 12, 11,  6, 0, 0, offset)));
                Assert.That(Station.NextEnergyPriceChange(ByTheDuration(90), started,  started),                  Is.EqualTo(new DateTimeOffset(2026, 12, 10, 10, 1, 31, TimeSpan.Zero)), "a reading no earlier than the change, at a whole second");
                Assert.That(Station.NextEnergyPriceChange(ByTheDuration(90), started,  started.AddMinutes(2)),    Is.Null);
            });

        }

        #endregion

        #region WhereThePriceOfEnergyChanges_TheMeterSignsAReading_AndTheCSMSIsTold()

        /// <summary>
        /// The meter is told the moment the price changes ahead of it, takes
        /// its reading then, and signs it into the document of the session; the
        /// CSMS is told with the very reading the meter took.
        /// </summary>
        [Test]
        public async Task WhereThePriceOfEnergyChanges_TheMeterSignsAReading_AndTheCSMSIsTold()
        {

            var signer = new SigningMeter();

            await using var meter = await MeterOnTheBench.Serving(pki, signer);
            await using var csms  = await ConnectedOverOCPP21(new CSMS());

            await SignedBy(meter);

            Station.TariffChangeReadBack = TimeSpan.FromSeconds(1);
            PricesChangeAfter(3);

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out var error), Is.True, error);

            await Until(() => Latest()?.State == SignedSessionState.Running, "the meter was not told the session began: " + Latest()?.ToJSON());

            var startedAt = Latest()!.StartedAt;

            await Until(() => signer.TariffChangeCommands.Count >= 1, "the meter was not told of the change");

            var (at, tariffText) = signer.TariffChangeCommands[0];

            Assert.Multiple(() => {
                Assert.That(at,          Is.Not.Null, "the meter was not told when");
                Assert.That(at,          Is.GreaterThanOrEqualTo(startedAt.AddSeconds(3)).And.LessThanOrEqualTo(startedAt.AddSeconds(4)));
                Assert.That(tariffText,  Is.Null, "a cut alone");
            });

            await Until(() => TariffChanged(csms) is not null,
                        () => "the CSMS was not told the price changed: " + String.Join(", ", csms.Requests("TransactionEvent").Select(request => request.ToString(Newtonsoft.Json.Formatting.None))));

            var changed = TariffChanged(csms)!;
            var sampled = changed["meterValue"]?[0]?["sampledValue"]?[0] as JObject;

            Assert.Multiple(() => {
                Assert.That(changed.Value<String>("eventType"),  Is.EqualTo("Updated"));
                Assert.That(sampled?.Value<Decimal>("value"),    Is.EqualTo(102500m), "not the reading the meter took");
                Assert.That(sampled?.Value<String>("context"),   Is.EqualTo("Other"));
                Assert.That(signer.Changes,                      Has.Count.EqualTo(1));
            });

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out error), Is.True, error);

            await Until(() => Latest()?.State == SignedSessionState.Signed, "the session was not signed: " + Latest()?.ToJSON());

            var readings = JObject.Parse(Latest()!.Document!.Split('|')[1])["RD"]!.Select(reading => reading.Value<String>("TX")).ToArray();

            Assert.Multiple(() => {
                Assert.That(readings,                         Is.EqualTo(new[] { "B", "T", "E" }));
                Assert.That(signer.TariffChangeCommands,      Has.Count.EqualTo(1), "a change where the price no longer changes");
            });

        }

        #endregion

        #region AMeterOfBeforeTheReadings_IsSaid_AndTheCSMSIsToldAllTheSame()

        /// <summary>
        /// A meter whose session model is of before the readings at a change of
        /// the tariff: the log says the energy across the change is billed at
        /// the lower price, and the CSMS is told of the change with the
        /// station's own reading.
        /// </summary>
        [Test]
        public async Task AMeterOfBeforeTheReadings_IsSaid_AndTheCSMSIsToldAllTheSame()
        {

            var signer = new SigningMeter(KnowsTariffChanges: false);

            await using var meter = await MeterOnTheBench.Serving(pki, signer);
            await using var csms  = await ConnectedOverOCPP21(new CSMS());

            await SignedBy(meter);

            Station.TariffChangeReadBack = TimeSpan.FromSeconds(1);
            PricesChangeAfter(2);

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out var error), Is.True, error);

            await Until(() => Latest()?.State == SignedSessionState.Running, "the meter was not told the session began: " + Latest()?.ToJSON());

            await Until(() => TariffChanged(csms) is not null, "the CSMS was not told the price changed");

            Assert.Multiple(() => {
                Assert.That(signer.TariffChangeCommands,  Is.Empty);
                Assert.That(Station.Log.Recent(500).Any(entry => entry.Message.Contains("billed at the lower price")),
                            Is.True, "the log does not say it");
            });

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out error), Is.True, error);

            await Until(() => Latest()?.State == SignedSessionState.Signed, "the session was not signed: " + Latest()?.ToJSON());

            Assert.That(Latest()!.Document, Does.Not.Contain("\"TX\":\"T\""));

        }

        #endregion


    }

}
