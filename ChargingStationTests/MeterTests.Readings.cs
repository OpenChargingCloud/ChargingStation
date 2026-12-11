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

using System.Globalization;

using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.OCPP.Node;

using OCPPv2_1  = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// What a meter read, what it is read for and how long a reading of it
    /// counts, as variables of its ModbusTLSClientController - and a meter
    /// named by its id in QueryModbus (white paper "Secure Modbus", section
    /// 9.7.3).
    /// </summary>
    public partial class MeterTests
    {

        #region TheReadingsOfAMeter_AreReadOnlyVariablesOfItsController()

        /// <summary>
        /// The power and the energy a meter read last, and when, are variables
        /// of its controller a CSMS reads and cannot write; a meter read
        /// nowhere has none.
        /// </summary>
        [Test]
        public async Task TheReadingsOfAMeter_AreReadOnlyVariablesOfItsController()
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);
            await Until(() => StateOf(1) == "reading" && MeterVariable(1, "ReadAt") is { Length: > 0 }, () => "the meter was not read: " + MeterOfEVSE(1));

            var drawn    = MeterVariable(1, "PowerImported");
            var back     = MeterVariable(1, "PowerExported");
            var imported = MeterVariable(1, "EnergyImported");
            var readAt   = MeterVariable(1, "ReadAt");

            Assert.Multiple(() => {

                Assert.That(Decimal.TryParse(drawn,    NumberStyles.Number, CultureInfo.InvariantCulture, out var w)   && w  >= 0, Is.True, drawn);
                Assert.That(Decimal.TryParse(back,     NumberStyles.Number, CultureInfo.InvariantCulture, out var wb)  && wb >= 0, Is.True, back);
                Assert.That(drawn == "0" || back == "0",                                                                         Is.True, "power drawn and flowing back at once");
                Assert.That(Decimal.TryParse(imported, NumberStyles.Number, CultureInfo.InvariantCulture, out var wh)  && wh >= 0, Is.True, imported);
                Assert.That(DateTimeOffset.TryParse(readAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) &&
                            (DateTimeOffset.UtcNow - at).Duration() < TimeSpan.FromMinutes(1),                                   Is.True, readAt);

                Assert.That(MeterVariable(2, "PowerImported"),  Is.Empty, "a meter read nowhere has a reading");
                Assert.That(MeterVariable(2, "ReadAt"),         Is.Empty);

            });

            var written = await SetMeterVariables(1, ("PowerImported", "5"), ("EnergyExported", "5"));

            Assert.That(written.Select(result => result.AttributeStatus), Has.None.EqualTo(OCPPv2_1.SetVariableStatus.Accepted), Said(written));

        }

        #endregion

        #region APurposeSetByACSMS_IsKeptWhenThePageSaves()

        /// <summary>
        /// What a CSMS sets a meter to be read for, and how long a reading
        /// counts, go into its entry of the file - and stay where an entry is
        /// saved without them, as a client that knows neither saves it. A purpose that is none
        /// and a timeout out of range are refused; an empty timeout is the
        /// reader's own.
        /// </summary>
        [Test]
        public async Task APurposeSetByACSMS_IsKeptWhenThePageSaves()
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            Assert.That(MeterVariable(1, "Purpose"), Is.EqualTo("Other"));

            var set = await SetMeterVariables(1, ("Purpose", "GridConnection"), ("ReadingTimeout", "30"));

            Assert.That(set.Select(result => result.AttributeStatus), Is.All.EqualTo(OCPPv2_1.SetVariableStatus.Accepted), Said(set));

            Assert.Multiple(() => {
                Assert.That(EntryInTheFile(1)!.Value<String>("purpose"),        Is.EqualTo("gridConnection"));
                Assert.That(EntryInTheFile(1)!.Value<Int64>("readingTimeout"),  Is.EqualTo(30));
                Assert.That(MeterVariable(1, "Purpose"),                         Is.EqualTo("GridConnection"));
                Assert.That(MeterVariable(1, "ReadingTimeout"),                  Is.EqualTo("30"));
            });

            // Saved on the page, as it saves an entry.
            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            Assert.Multiple(() => {
                Assert.That(EntryInTheFile(1)!.Value<String>("purpose"),        Is.EqualTo("gridConnection"), "the page's save took the purpose away");
                Assert.That(EntryInTheFile(1)!.Value<Int64>("readingTimeout"),  Is.EqualTo(30),               "the page's save took the timeout away");
            });

            var wrong = await SetMeterVariables(1, ("Purpose", "Load"));
            var zero  = await SetMeterVariables(1, ("ReadingTimeout", "0"));

            Assert.Multiple(() => {
                Assert.That(wrong.Single().AttributeStatus,              Is.Not.EqualTo(OCPPv2_1.SetVariableStatus.Accepted), Said(wrong));
                Assert.That(zero. Single().AttributeStatus,              Is.Not.EqualTo(OCPPv2_1.SetVariableStatus.Accepted), Said(zero));
                Assert.That(EntryInTheFile(1)!.Value<String>("purpose"), Is.EqualTo("gridConnection"));
            });

            var unset = await SetMeterVariables(1, ("ReadingTimeout", ""), ("Purpose", "Other"));

            Assert.That(unset.Select(result => result.AttributeStatus), Is.All.EqualTo(OCPPv2_1.SetVariableStatus.Accepted), Said(unset));

            Assert.Multiple(() => {
                Assert.That(EntryInTheFile(1)!.ContainsKey("readingTimeout"),  Is.False);
                Assert.That(EntryInTheFile(1)!.ContainsKey("purpose"),         Is.False);
                Assert.That(MeterVariable(1, "ReadingTimeout"),                 Is.Empty);
            });

        }

        #endregion

        #region ThePage_ShowsAndSavesWhatAMeterIsReadFor()

        /// <summary>
        /// The Meters page has what a meter is read for and how long a reading
        /// of it counts, with the station's own time where it says none; saved
        /// there, both go into the meter's entry and to its controller, and a
        /// timeout of null is the station's own again.
        /// </summary>
        [Test]
        public async Task ThePage_ShowsAndSavesWhatAMeterIsReadFor()
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            var page = Station.MetersConfigurationJSON();

            Assert.Multiple(() => {
                Assert.That(OnThePage(page, 1)?.Value<String>("purpose"),        Is.EqualTo("other"));
                Assert.That(OnThePage(page, 1)?["readingTimeout"]?.Type,         Is.EqualTo(JTokenType.Null));
                Assert.That(page["defaults"]?.Value<Int32>("readingTimeout"),    Is.EqualTo((Int32) Math.Ceiling((3 * Station.MeterReadInterval).TotalSeconds + 5)),
                            "not three read intervals and the five seconds of a timeout");
            });

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port, new JProperty("purpose", "gridConnection"), new JProperty("readingTimeout", 30));

            page = Station.MetersConfigurationJSON();

            Assert.Multiple(() => {
                Assert.That(OnThePage(page, 1)?.Value<String>("purpose"),        Is.EqualTo("gridConnection"));
                Assert.That(OnThePage(page, 1)?.Value<Int32>("readingTimeout"),  Is.EqualTo(30));
                Assert.That(EntryInTheFile(1)!.Value<String>("purpose"),          Is.EqualTo("gridConnection"));
                Assert.That(MeterVariable(1, "Purpose"),                           Is.EqualTo("GridConnection"));
                Assert.That(MeterVariable(1, "ReadingTimeout"),                    Is.EqualTo("30"));
            });

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port, new JProperty("purpose", "gridConnection"), new JProperty("readingTimeout", JValue.CreateNull()));

            Assert.Multiple(() => {
                Assert.That(OnThePage(Station.MetersConfigurationJSON(), 1)?["readingTimeout"]?.Type,  Is.EqualTo(JTokenType.Null));
                Assert.That(EntryInTheFile(1)!.ContainsKey("readingTimeout"),                           Is.False, "a timeout of null was not the station's own");
                Assert.That(MeterVariable(1, "ReadingTimeout"),                                         Is.Empty);
                Assert.That(MeterVariable(1, "Purpose"),                                                Is.EqualTo("GridConnection"));
            });

        }

        /// <summary>The meter of an EVSE as the Meters page is given it.</summary>
        private static JObject? OnThePage(JObject Page, Byte EVSE)

            => (Page["meters"] as JArray)!.
                   OfType<JObject>().
                   FirstOrDefault(meter => meter.Value<Byte>("evse") == EVSE);

        #endregion

        #region AMeterWhoseReadingNoLongerCounts_IsUnreachable()

        /// <summary>
        /// A meter whose last reading is older than its ReadingTimeout is
        /// unreachable, and its readings are empty, until it is read again.
        /// </summary>
        [Test]
        public async Task AMeterWhoseReadingNoLongerCounts_IsUnreachable()
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            // Read every 6 seconds, a reading counting for one: between two
            // readings the meter is unreachable.
            Station.MeterReadInterval = TimeSpan.FromSeconds(6);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port, new JProperty("readingTimeout", 1));

            await Until(() => StateOf(1) == "reading",                  () => "the meter was not read: "                         + MeterOfEVSE(1));
            await Until(() => MeterVariable(1, "State") == "unreachable", () => "a reading that no longer counts still counted: " + MeterOfEVSE(1), 4);

            Assert.Multiple(() => {
                Assert.That(StateOf(1),                         Is.EqualTo("unreachable"));
                Assert.That(MeterVariable(1, "PowerImported"),  Is.Empty);
                Assert.That(MeterVariable(1, "EnergyImported"), Is.Empty);
                Assert.That(MeterVariable(1, "ReadAt"),         Is.Empty);
            });

            await Until(() => MeterVariable(1, "State") == "reading",     () => "read again, the meter did not count again: "     + MeterOfEVSE(1), 10);

        }

        #endregion

        #region QueryModbus_AMeterNamedByItsId_IsTheMeterOfThatEVSE()

        /// <summary>
        /// A station's meters are named by the numbers of their EVSEs: a
        /// QueryModbus of the meter "2" asks the meter of EVSE 2; a meter of no
        /// EVSE is none, and an EVSE and a meter at once are refused.
        /// </summary>
        [Test]
        public async Task QueryModbus_AMeterNamedByItsId_IsTheMeterOfThatEVSE()
        {

            await TheMeterOfEVSE2IsRead();

            var result = await Station.QueryModbusAsync(new ModbusQuery(null, 3, 40000, 2, null, null, null, null, false, null, "test", Meter: "2"));

            Assert.Multiple(() => {
                Assert.That(result.RejectedWith,  Is.Null,                                     result.Error);
                Assert.That(result.Outcome,       Is.EqualTo("Answered"),                      result.Error);
                Assert.That(result.EVSE,          Is.EqualTo(2));
                Assert.That(result.Registers,     Is.EqualTo(new UInt16[] { 0x5375, 0x6E53 }), "not \"SunS\"");
            });

            async Task<String?> Reason(UInt32? EVSE, String? Meter)
                => (await Station.QueryModbusAsync(new ModbusQuery(EVSE, 3, 40000, 2, null, null, null, null, false, null, "test", Meter))).RejectedWith;

            var reasons = new[] { await Reason(null, "grid-1"),
                                  await Reason(null, "9"),
                                  await Reason(null, "1"),
                                  await Reason(2,    "2"),
                                  await Reason(null, null) };

            Assert.That(reasons, Is.EqualTo(new[] { ModbusQueryRefusals.NoMeter,
                                                    ModbusQueryRefusals.NoMeter,
                                                    ModbusQueryRefusals.NoMeter,          // the meter of an EVSE read nowhere
                                                    ModbusQueryRefusals.InvalidRequest,
                                                    ModbusQueryRefusals.InvalidRequest }));

        }

        #endregion

    }

}
