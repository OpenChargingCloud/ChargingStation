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

            => TariffsChanged(CSMS).FirstOrDefault();

        private static JObject[] TariffsChanged(CSMS CSMS)

            => [.. CSMS.Requests("TransactionEvent").
                        Select(request => request[3] as JObject).
                        Where (request => request?.Value<String>("triggerReason") == "TariffChanged").
                        Cast<JObject>()];

        /// <summary>
        /// The transactionId of the transaction the CSMS was told began.
        /// </summary>
        private static String? Started(CSMS CSMS)

            => CSMS.Requests("TransactionEvent").
                    Select(request => request[3] as JObject).
                    FirstOrDefault(request => request?.Value<String>("eventType") == "Started")?
                    ["transactionInfo"]?["transactionId"]?.Value<String>();

        /// <summary>
        /// A ChangeTransactionTariff of the CSMS, and the status the station
        /// answered it with.
        /// </summary>
        private static async Task<String?> ChangeTariff(CSMS             CSMS,
                                                        String           TransactionId,
                                                        OCPPv2_1.Tariff  Tariff)

            => (await ChangeTariffAnswer(CSMS, TransactionId, Tariff))?["status"]?.Value<String>();

        /// <summary>
        /// The whole answer of the station to a new tariff: its status, and
        /// why, if it says.
        /// </summary>
        private static async Task<JToken?> ChangeTariffAnswer(CSMS             CSMS,
                                                              String           TransactionId,
                                                              OCPPv2_1.Tariff  Tariff)
        {

            var id = Guid.NewGuid().ToString();

            await CSMS.Ask(new JArray(2, id, "ChangeTransactionTariff",
                                      new JObject(
                                          new JProperty("transactionId",  TransactionId),
                                          new JProperty("tariff",         Tariff.ToJSON())
                                      )).ToString(Newtonsoft.Json.Formatting.None));

            var answer = await CSMS.Sent(message => message[0].Value<Int32>() is 3 or 4 &&
                                                    message[1].Value<String>() == id);

            Assert.That(answer,                     Is.Not.Null,  "the station did not answer the ChangeTransactionTariff");
            Assert.That(answer![0].Value<Int32>(),  Is.EqualTo(3), "the station refused the ChangeTransactionTariff: " + answer.ToString(Newtonsoft.Json.Formatting.None));

            return answer[2];

        }

        /// <summary>
        /// A tariff of the given id: 0.40 per kWh up to the given time since the
        /// start of a charge, 0.60 after - or 0.40 throughout.
        /// </summary>
        private static OCPPv2_1.Tariff Given(String     Id,
                                             TimeSpan?  ChangesAfter  = null,
                                             Currency?  Currency      = null)

            => new (
                   Id:        OCPPv2_1.Tariff_Id.Parse(Id),
                   Currency:  Currency ?? org.GraphDefined.Vanaheimr.Illias.Currency.EUR,
                   Energy:    new OCPPv2_1.TariffEnergy(
                                  ChangesAfter is TimeSpan after
                                      ? [
                                            new OCPPv2_1.TariffEnergyPrice(0.40m, Conditions: new OCPPv2_1.TariffConditions(MaxTime: after)),
                                            new OCPPv2_1.TariffEnergyPrice(0.60m)
                                        ]
                                      : [ new OCPPv2_1.TariffEnergyPrice(0.40m) ]
                              )
               );


        /// <summary>
        /// The payload of an OCMF document: read by the depth of its braces,
        /// as its tariff text may hold the bars that separate its periods.
        /// </summary>
        private static JObject PayloadOf(String Document)
        {

            var start = Document.IndexOf('{');
            var depth = 0;
            var quote = false;

            for (var i = start; i < Document.Length; i++)
            {

                var c = Document[i];

                if (quote)
                {
                    if      (c == '\\') i++;
                    else if (c == '"')  quote = false;
                }
                else if (c == '"')  quote = true;
                else if (c == '{')  depth++;
                else if (c == '}' && --depth == 0)
                    return JObject.Parse(Document[start..(i + 1)]);

            }

            throw new FormatException("No payload in: " + Document);

        }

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

        #region ATariffText_SaysThePricesOfItsPeriod_GrossInCents()

        /// <summary>
        /// The tariff text (OCMF "TT") of a period, as agreed at the Bonner
        /// Eichrechtstage: the prices in force when it begins, gross in cents;
        /// the start fee in the first period alone; idle time a blocking fee
        /// after charging (002), the charging time alone a price per minute
        /// (003) - none for another currency than the euro.
        /// </summary>
        [Test]
        public void ATariffText_SaysThePricesOfItsPeriod_GrossInCents()
        {

            var vat      = new[] { new OCPPv2_1.TaxRate(OCPPv2_1.TaxType.VAT, Percentage.Parse(19m)) };
            var started  = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

            var energy   = new OCPPv2_1.Tariff(
                               Id:        OCPPv2_1.Tariff_Id.Parse("ENERGY"),
                               Currency:  Currency.EUR,
                               FixedFee:  new OCPPv2_1.TariffFixed([ new OCPPv2_1.TariffFixedPrice(0.840336m) ], vat),
                               Energy:    new OCPPv2_1.TariffEnergy([
                                              new OCPPv2_1.TariffEnergyPrice(0.411765m, Conditions: new OCPPv2_1.TariffConditions(MaxTime: TimeSpan.FromMinutes(30))),
                                              new OCPPv2_1.TariffEnergyPrice(0.495798m)
                                          ], vat)
                           );

            var idle     = new OCPPv2_1.Tariff(
                               Id:        OCPPv2_1.Tariff_Id.Parse("IDLE"),
                               Currency:  Currency.EUR,
                               Energy:    new OCPPv2_1.TariffEnergy([ new OCPPv2_1.TariffEnergyPrice(0.35m) ]),
                               IdleTime:  new OCPPv2_1.TariffTime  ([ new OCPPv2_1.TariffTimePrice  (0.105042m) ], vat)
                           );

            var time     = new OCPPv2_1.Tariff(
                               Id:            OCPPv2_1.Tariff_Id.Parse("TIME"),
                               Currency:      Currency.EUR,
                               ChargingTime:  new OCPPv2_1.TariffTime([ new OCPPv2_1.TariffTimePrice(0.05m) ])
                           );

            var dollars  = new OCPPv2_1.Tariff(
                               Id:        OCPPv2_1.Tariff_Id.Parse("USD"),
                               Currency:  Currency.USD,
                               Energy:    new OCPPv2_1.TariffEnergy([ new OCPPv2_1.TariffEnergyPrice(0.35m) ])
                           );

            Assert.Multiple(() => {
                Assert.That(Station.TariffTextOf(energy,   started,  started,                 First: true),   Is.EqualTo("001;EUR;100;49;0;0"));
                Assert.That(Station.TariffTextOf(energy,   started,  started.AddMinutes(30),  First: false),  Is.EqualTo("001;EUR;0;59;0;0"),  "the start fee once, the price after 30 minutes");
                Assert.That(Station.TariffTextOf(idle,     started,  started,                 First: true),   Is.EqualTo("002;EUR;0;35;12.5"));
                Assert.That(Station.TariffTextOf(time,     started,  started,                 First: true),   Is.EqualTo("003;EUR;0;5"));
                Assert.That(Station.TariffTextOf(dollars,  started,  started,                 First: true),   Is.Null);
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
                Assert.That(tariffText,  Is.EqualTo("001;EUR;0;50;0;0"), "not the tariff text of the period that begins there");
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

            var payload  = PayloadOf(Latest()!.Document!);
            var readings = payload["RD"]!.Select(reading => reading.Value<String>("TX")).ToArray();

            Assert.Multiple(() => {
                Assert.That(readings,                         Is.EqualTo(new[] { "B", "T", "E" }));
                Assert.That(payload.Value<String>("TT"),      Is.EqualTo("001;EUR;0;30;0;0|001;EUR;0;50;0;0"), "not the tariff of each period, in order");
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

        #region ANewTariffForARunningTransaction_IsReadAtOnce_AndItsNextChangeIsPlanned()

        /// <summary>
        /// A ChangeTransactionTariff of the CSMS: the meter takes its reading at
        /// once, the CSMS is told with it and the id of the new tariff, and the
        /// meter is told the next change of the new tariff - which replaces
        /// the one of the tariff before.
        /// </summary>
        [Test]
        public async Task ANewTariffForARunningTransaction_IsReadAtOnce_AndItsNextChangeIsPlanned()
        {

            var signer = new SigningMeter();

            await using var meter = await MeterOnTheBench.Serving(pki, signer);
            await using var csms  = await ConnectedOverOCPP21(new CSMS());

            await SignedBy(meter);

            Station.TariffChangeReadBack = TimeSpan.FromSeconds(1);
            PricesChangeAfter(3600);

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out var error), Is.True, error);

            await Until(() => Latest()?.State == SignedSessionState.Running, "the meter was not told the session began: " + Latest()?.ToJSON());
            await Until(() => Started(csms) is not null, "the CSMS was not told the transaction began");
            await Until(() => signer.TariffChangeCommands.Count >= 1, "the meter was not told of the change of the default tariff");

            var startedAt    = Latest()!.StartedAt;
            var transaction  = Started(csms)!;

            // The new tariff changes its price four seconds from now.
            var after   = TimeSpan.FromSeconds(Math.Ceiling((DateTimeOffset.UtcNow - startedAt).TotalSeconds) + 4);
            var status  = await ChangeTariff(csms, transaction, Given("NEW", after));

            Assert.That(status, Is.EqualTo("Accepted"));

            await Until(() => TariffsChanged(csms).Length >= 2,
                        () => "the CSMS was not told of the new tariff and of its change: " + String.Join(", ", csms.Requests("TransactionEvent").Select(request => request.ToString(Newtonsoft.Json.Formatting.None))));

            var told      = TariffsChanged(csms);
            var atOnce    = told[0];
            var sampled   = atOnce["meterValue"]?[0]?["sampledValue"]?[0] as JObject;
            var commands  = signer.TariffChangeCommands.ToArray();

            Assert.Multiple(() => {

                Assert.That(atOnce["transactionInfo"]?["tariffId"]?.Value<String>(),   Is.EqualTo("NEW"),   "not told which tariff it is charged by now");
                Assert.That(sampled?.Value<Decimal>("value"),                          Is.EqualTo(102500m), "not the reading the meter took");
                Assert.That(sampled?.Value<String>("context"),                         Is.EqualTo("Other"));
                Assert.That(told[1]["transactionInfo"]?["tariffId"]?.Value<String>(),  Is.EqualTo("NEW"));

                Assert.That(commands,          Has.Length.EqualTo(3), "the default tariff's change, the new tariff at once, its change");
                Assert.That(commands[0].At,    Is.GreaterThan(startedAt.AddSeconds(3500)), "the default tariff's change");
                Assert.That(commands[1].At,    Is.Null, "not at once");
                Assert.That(commands[2].At,    Is.GreaterThanOrEqualTo(startedAt + after).And.LessThanOrEqualTo(startedAt + after + TimeSpan.FromSeconds(1)), "not the new tariff's change");

                Assert.That(commands[0].TariffText,  Is.EqualTo("001;EUR;0;50;0;0"), "the default tariff after its change");
                Assert.That(commands[1].TariffText,  Is.EqualTo("001;EUR;0;40;0;0"), "the new tariff now");
                Assert.That(commands[2].TariffText,  Is.EqualTo("001;EUR;0;60;0;0"), "the new tariff after its change");

            });

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out error), Is.True, error);

            await Until(() => Latest()?.State == SignedSessionState.Signed, "the session was not signed: " + Latest()?.ToJSON());

            var payload  = PayloadOf(Latest()!.Document!);
            var readings = payload["RD"]!.Select(reading => reading.Value<String>("TX")).ToArray();

            Assert.Multiple(() => {
                Assert.That(readings,                     Is.EqualTo(new[] { "B", "T", "T", "E" }), "the change of the tariff before was not replaced");
                Assert.That(payload.Value<String>("TT"),  Is.EqualTo("001;EUR;0;30;0;0|001;EUR;0;40;0;0|001;EUR;0;60;0;0"), "not the tariff of each period, in order");
            });

        }

        #endregion

        #region ANewTariffWithoutAChangeOfItsOwn_TellsTheMeterTheReadingBeforeAgain_WithItsText()

        /// <summary>
        /// A new tariff whose price does not change: the reading the meter was
        /// told of for the tariff before, which it cannot be told to forget,
        /// is told again with the text of the new tariff - the period that
        /// would begin there is not charged by the tariff before.
        /// </summary>
        [Test]
        public async Task ANewTariffWithoutAChangeOfItsOwn_TellsTheMeterTheReadingBeforeAgain_WithItsText()
        {

            var signer = new SigningMeter();

            await using var meter = await MeterOnTheBench.Serving(pki, signer);
            await using var csms  = await ConnectedOverOCPP21(new CSMS());

            await SignedBy(meter);

            Station.TariffChangeReadBack = TimeSpan.FromSeconds(1);
            PricesChangeAfter(3600);

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out var error), Is.True, error);

            await Until(() => Latest()?.State == SignedSessionState.Running, "the meter was not told the session began: " + Latest()?.ToJSON());
            await Until(() => Started(csms) is not null, "the CSMS was not told the transaction began");
            await Until(() => signer.TariffChangeCommands.Count >= 1, "the meter was not told of the change of the default tariff");

            Assert.That(await ChangeTariff(csms, Started(csms)!, Given("FLAT")), Is.EqualTo("Accepted"));

            await Until(() => signer.TariffChangeCommands.Count >= 3, () => "the meter was not told the reading before again: " + String.Join(", ", signer.TariffChangeCommands));

            var commands = signer.TariffChangeCommands.ToArray();

            Assert.Multiple(() => {
                Assert.That(commands[0].TariffText,  Is.EqualTo("001;EUR;0;50;0;0"));
                Assert.That(commands[1].At,          Is.Null, "not at once");
                Assert.That(commands[1].TariffText,  Is.EqualTo("001;EUR;0;40;0;0"));
                Assert.That(commands[2].At,          Is.EqualTo(commands[0].At), "not the reading before");
                Assert.That(commands[2].TariffText,  Is.EqualTo("001;EUR;0;40;0;0"), "the text of the tariff before");
            });

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out error), Is.True, error);

            await Until(() => Latest()?.State == SignedSessionState.Signed, "the session was not signed: " + Latest()?.ToJSON());

            Assert.That(PayloadOf(Latest()!.Document!).Value<String>("TT"), Is.EqualTo("001;EUR;0;30;0;0|001;EUR;0;40;0;0"));

        }

        #endregion

        #region ANewTariffOverOCPP16_IsReadAtOnce_AsOverOCPP21()

        /// <summary>
        /// The ChangeTransactionTariff of OCPP 1.6 here - a message of its own,
        /// the tariff of OCPP 2.1 - of a transaction by the id the CSMS gave
        /// it: the meter takes its reading at once, with the text of the new
        /// tariff, as over OCPP 2.1. One of a transaction the CSMS gave no
        /// station is refused, its status info as OCPP 1.6 has it.
        /// </summary>
        [Test]
        public async Task ANewTariffOverOCPP16_IsReadAtOnce_AsOverOCPP21()
        {

            var signer = new SigningMeter();

            await using var meter = await MeterOnTheBench.Serving(pki, signer);

            await using var csms = new CSMS();

            Assert.That(Station.Connections.TryAddConnection(I18NString.Create("A CSMS of OCPP 1.6"), URL.Parse($"ws://127.0.0.1:{csms.Port}/cs001"), "CSMS", true, null, null,
                                                             out var connection, out var error, OCPPVersion: "1.6"),
                        Is.True, error);

            _ = Station.SendBootNotifications();

            await Until(() => Station.RegistrationJSON()["1.6"]?["state"]?.Value<String>() == "Accepted",
                        () => $"the station did not register: {Station.OutboundConnections.GetValueOrDefault(connection!)}");

            await SignedBy(meter);

            PricesChangeAfter(3600);

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out error), Is.True, error);

            await Until(() => Latest()?.State == SignedSessionState.Running, "the meter was not told the session began: " + Latest()?.ToJSON());
            await Until(() => csms.Requests("StartTransaction").Length >= 1, "the CSMS was not told the transaction began");
            await Until(() => signer.TariffChangeCommands.Count >= 1, "the meter was not told of the change of the default tariff");

            async Task<JToken?> ChangeTariff16(Int64 TransactionId)
            {

                var id = Guid.NewGuid().ToString();

                await csms.Ask(new JArray(2, id, "ChangeTransactionTariff",
                                          new JObject(
                                              new JProperty("transactionId",  TransactionId),
                                              new JProperty("tariff",         Given("NEW").ToJSON())
                                          )).ToString(Newtonsoft.Json.Formatting.None));

                var answer = await csms.Sent(message => message[0].Value<Int32>() is 3 or 4 &&
                                                        message[1].Value<String>() == id);

                Assert.That(answer,                     Is.Not.Null,  "the station did not answer the ChangeTransactionTariff");
                Assert.That(answer![0].Value<Int32>(),  Is.EqualTo(3), "the station refused the ChangeTransactionTariff: " + answer.ToString(Newtonsoft.Json.Formatting.None));

                return answer[2];

            }

            var notHere  = await ChangeTariff16(999);
            var taken    = await ChangeTariff16(4711);

            await Until(() => signer.TariffChangeCommands.Count >= 2, "the meter was not told of the new tariff");

            var commands = signer.TariffChangeCommands.ToArray();

            Assert.Multiple(() => {

                Assert.That(notHere?["status"]?.Value<String>(),                        Is.EqualTo("TxNotFound"));
                Assert.That(notHere?["statusInfo"]?["reasonCode"]?.Value<String>(),     Is.EqualTo("TxNotFound"));
                Assert.That(notHere?["statusInfo"]?["additionalInfo"]?.Value<String>(), Is.EqualTo("No transaction '999' is running here."));

                Assert.That(taken?["status"]?.Value<String>(),                          Is.EqualTo("Accepted"));

                Assert.That(commands[1].At,          Is.Null, "not at once");
                Assert.That(commands[1].TariffText,  Is.EqualTo("001;EUR;0;40;0;0"), "the new tariff now");

            });

        }

        #endregion

        #region ANewTariff_IsRefusedForATransactionNotHere_OrInAnotherCurrency_AndToldWithoutAMeter()

        /// <summary>
        /// A ChangeTransactionTariff for a transaction not running here is
        /// refused, as is a tariff in another currency than the one before;
        /// a transaction without a meter that signs is told of its new tariff
        /// all the same.
        /// </summary>
        [Test]
        public async Task ANewTariff_IsRefusedForATransactionNotHere_OrInAnotherCurrency_AndToldWithoutAMeter()
        {

            await using var csms = await ConnectedOverOCPP21(new CSMS());

            PricesChangeAfter(3600);

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out var error), Is.True, error);

            await Until(() => Started(csms) is not null, "the CSMS was not told the transaction began");

            var transaction  = Started(csms)!;

            var notHere      = await ChangeTariff(csms, "NOT-HERE",   Given("NEW"));
            var dollars      = await ChangeTariffAnswer(csms, transaction,  Given("USD", Currency: Currency.USD));
            var taken        = await ChangeTariff(csms, transaction,  Given("NEW"));

            Assert.Multiple(() => {
                Assert.That(notHere,  Is.EqualTo("TxNotFound"));
                Assert.That(dollars?["status"]?.Value<String>(),                        Is.EqualTo("NoCurrencyChange"));
                Assert.That(dollars?["statusInfo"]?["additionalInfo"]?.Value<String>(),  Is.EqualTo($"Transaction '{transaction}' is charged in EUR, not in USD."));
                Assert.That(taken,    Is.EqualTo("Accepted"));
            });

            await Until(() => TariffChanged(csms) is not null, "the CSMS was not told of the new tariff");

            Assert.Multiple(() => {
                Assert.That(TariffsChanged(csms),                                                Has.Length.EqualTo(1), "told of a tariff it refused");
                Assert.That(TariffChanged(csms)!["transactionInfo"]?["tariffId"]?.Value<String>(), Is.EqualTo("NEW"));
                Assert.That(TariffChanged(csms)!.Value<String>("eventType"),                     Is.EqualTo("Updated"));
            });

        }

        #endregion


    }

}
