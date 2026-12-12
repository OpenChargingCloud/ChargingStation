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
using System.Net;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.PKI;

using cloud.charging.open.protocols.WWCP.Node.TestKit;

using I18NString  = org.GraphDefined.Vanaheimr.Illias.I18NString;
using URL         = org.GraphDefined.Vanaheimr.Hermod.HTTP.URL;
using CSMS        = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// What the owner of a transaction is told of the meter while the
    /// transaction runs (round T1b): nothing by default; every so many seconds
    /// the measurands set, once the interval is set - over OCPP 1.6 as
    /// MeterValueSampleInterval and MeterValuesSampledData, over OCPP 2.1 as
    /// SampledDataCtrlr's TxUpdatedInterval and TxUpdatedMeasurands, at the
    /// station's API, at its console and in its file - one setting, whichever
    /// way it is said.
    /// </summary>
    public partial class MeterTests
    {

        #region (private) Helpers

        /// <summary>
        /// A CSMS of the given version the station registered at, and the meter
        /// of EVSE 1 read.
        /// </summary>
        private async Task<CSMS> RegisteredAndMetered(String Version)
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            await Until(() => Station.MeterOf(1)?.Reading is not null, "the meter was not read: " + MeterOfEVSE(1));

            var csms = new CSMS();

            Assert.That(Station.Connections.TryAddConnection(I18NString.Create($"A CSMS of OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{csms.Port}/cs001"), "CSMS", true, null, null,
                                                             out var connection, out var error, OCPPVersion: Version),
                        Is.True, error);

            _ = Station.SendBootNotifications();

            await Until(() => Station.RegistrationJSON()[Version]?["state"]?.Value<String>() == "Accepted",
                        () => $"the station did not register: {Station.OutboundConnections.GetValueOrDefault(connection!)}, {Station.RegistrationJSON().ToString(Formatting.None)}");

            return csms;

        }

        /// <summary>
        /// What the station answers the CSMS's request.
        /// </summary>
        private static async Task<JObject> AnswerTo(CSMS CSMS, String Id, String Action, JObject Payload)
        {

            await CSMS.Ask(new JArray(2, Id, Action, Payload).ToString(Formatting.None));

            var answer = await CSMS.Sent(message => message[0].Value<Int32>() is 3 or 4 && message[1].Value<String>() == Id);

            Assert.That(answer,    Is.Not.Null,                  $"{Action} was not answered");
            Assert.That(answer![0].Value<Int32>(), Is.EqualTo(3), $"{Action} was answered with an error: {answer.ToString(Formatting.None)}");

            return (JObject) answer[2];

        }

        /// <summary>
        /// Set the interval and the measurands over OCPP, and say what the
        /// station answered to each.
        /// </summary>
        private static async Task<(String Interval, String Measurands)> SetOverOCPP(CSMS CSMS, String Version, String Id, String Interval, String Measurands)
        {

            if (Version == "2.1")
            {

                var answer = await AnswerTo(CSMS, Id, "SetVariables",
                                            JObject.Parse($$$"""
                                                {"setVariableData":[
                                                    {"attributeValue":"{{{Interval}}}",   "component":{"name":"SampledDataCtrlr"},"variable":{"name":"TxUpdatedInterval"}},
                                                    {"attributeValue":"{{{Measurands}}}", "component":{"name":"SampledDataCtrlr"},"variable":{"name":"TxUpdatedMeasurands"}}
                                                ]}
                                                """));

                var results = answer["setVariableResult"] as JArray;

                return (results?[0]?["attributeStatus"]?.Value<String>() ?? "none",
                        results?[1]?["attributeStatus"]?.Value<String>() ?? "none");

            }

            var interval   = await AnswerTo(CSMS, Id + "-a", "ChangeConfiguration", new JObject(new JProperty("key", "MeterValueSampleInterval"), new JProperty("value", Interval)));
            var measurands = await AnswerTo(CSMS, Id + "-b", "ChangeConfiguration", new JObject(new JProperty("key", "MeterValuesSampledData"),   new JProperty("value", Measurands)));

            return (interval.  Value<String>("status") ?? "none",
                    measurands.Value<String>("status") ?? "none");

        }

        /// <summary>
        /// What the station says over OCPP the interval and the measurands are.
        /// </summary>
        private static async Task<(String? Interval, String? Measurands)> ReadOverOCPP(CSMS CSMS, String Version, String Id)
        {

            if (Version == "2.1")
            {

                var answer = await AnswerTo(CSMS, Id, "GetVariables",
                                            JObject.Parse("""
                                                {"getVariableData":[
                                                    {"component":{"name":"SampledDataCtrlr"},"variable":{"name":"TxUpdatedInterval"}},
                                                    {"component":{"name":"SampledDataCtrlr"},"variable":{"name":"TxUpdatedMeasurands"}}
                                                ]}
                                                """));

                var results = answer["getVariableResult"] as JArray;

                return (results?[0]?["attributeValue"]?.Value<String>(),
                        results?[1]?["attributeValue"]?.Value<String>());

            }

            var keys = (await AnswerTo(CSMS, Id, "GetConfiguration",
                                       new JObject(new JProperty("key", new JArray("MeterValueSampleInterval", "MeterValuesSampledData")))))
                           ["configurationKey"] as JArray;

            String? ValueOf(String Key)
                => keys?.OfType<JObject>().FirstOrDefault(key => key.Value<String>("key") == Key)?.Value<String>("value");

            return (ValueOf("MeterValueSampleInterval"), ValueOf("MeterValuesSampledData"));

        }

        /// <summary>
        /// The samples the CSMS was sent: TransactionEvents "Updated" of OCPP
        /// 2.1, MeterValues of OCPP 1.6.
        /// </summary>
        private static JObject[] SamplesAt(CSMS CSMS, String Version)

            => Version == "2.1"
                   ? [.. CSMS.Requests("TransactionEvent").Select(request => (JObject) request[3]).Where(json => json.Value<String>("eventType") == "Updated")]
                   : [.. CSMS.Requests("MeterValues").     Select(request => (JObject) request[3])];

        private JObject? MeterValuesInTheFile()
            => TheConfigurationFile.In(Directory)["meterValues"] as JObject;

        #endregion


        #region NothingIsToldWhileATransactionRuns_UntilAnIntervalIsSet(Version)

        /// <summary>
        /// By default, the owner of a transaction is told of its start and its
        /// end, and of nothing in between - although the meter is read all
        /// along.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task NothingIsToldWhileATransactionRuns_UntilAnIntervalIsSet(String Version)
        {

            await using var csms = await RegisteredAndMetered(Version);

            Assert.That(Station.MeterValuesInterval_s,  Is.Zero);
            Assert.That(Station.MeterValuesMeasurands,  Is.EqualTo(new[] { "Energy.Active.Import.Register" }));

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out var error), Is.True, error);

            await Until(() => csms.Requests(Version == "2.1" ? "TransactionEvent" : "StartTransaction").Length >= 1, "the CSMS was not told the transaction began");

            await Task.Delay(TimeSpan.FromSeconds(2.5));

            Assert.That(SamplesAt(csms, Version), Is.Empty, "the CSMS was told meter values nobody asked for");

        }

        #endregion

        #region TheIntervalSetOverOCPP_TellsTheMeterWhileTheTransactionRuns_AndNotAfter(Version)

        /// <summary>
        /// The interval and the measurands set over OCPP, while a transaction
        /// runs: from then on the CSMS is told the measurands of the meter, as
        /// last read, every second - as samples of the transaction - and
        /// nothing once it ended. The setting goes into the file.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task TheIntervalSetOverOCPP_TellsTheMeterWhileTheTransactionRuns_AndNotAfter(String Version)
        {

            await using var csms = await RegisteredAndMetered(Version);

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out var error), Is.True, error);

            await Until(() => csms.Requests(Version == "2.1" ? "TransactionEvent" : "StartTransaction").Length >= 1, "the CSMS was not told the transaction began");

            var (interval, measurands) = await SetOverOCPP(csms, Version, "set-1", "1", "Energy.Active.Import.Register,Power.Active.Import");

            Assert.Multiple(() => {
                Assert.That(interval,                         Is.EqualTo("Accepted"));
                Assert.That(measurands,                       Is.EqualTo("Accepted"));
                Assert.That(Station.MeterValuesInterval_s,    Is.EqualTo(1));
                Assert.That(Station.MeterValuesMeasurands,    Is.EqualTo(new[] { "Energy.Active.Import.Register", "Power.Active.Import" }));
                Assert.That(MeterValuesInTheFile()?.ToString(Formatting.None),
                            Is.EqualTo("""{"interval":1,"measurands":["Energy.Active.Import.Register","Power.Active.Import"]}"""),
                            "the setting is not in the file");
            });

            await Until(() => SamplesAt(csms, Version).Length >= 2,
                        () => $"the CSMS was not told the meter twice: {String.Join(", ", csms.Received.Select(message => message.ToString(Formatting.None)))}");

            var reading = Station.MeterOf(1)!.Reading!;
            var samples = SamplesAt(csms, Version);

            if (Version == "2.1")
            {

                var started = (JObject) csms.Requests("TransactionEvent")[0][3];

                Assert.Multiple(() => {

                    Assert.That(samples.Select(sample => sample.Value<Int32>("seqNo")),
                                Is.EqualTo(Enumerable.Range(started.Value<Int32>("seqNo") + 1, samples.Length)),
                                "the samples are not counted on from the start");

                    foreach (var sample in samples)
                    {

                        var sampled = (sample["meterValue"]![0]!["sampledValue"] as JArray)!.OfType<JObject>().ToArray();

                        Assert.That(sample.Value<String>("triggerReason"),                         Is.EqualTo("MeterValuePeriodic"));
                        Assert.That(sample["transactionInfo"]?.Value<String>("transactionId"),     Is.EqualTo(started["transactionInfo"]?.Value<String>("transactionId")));
                        Assert.That(sample["transactionInfo"]?.Value<String>("chargingState"),     Is.EqualTo("Charging"));
                        Assert.That(sample["evse"]?.Value<Int32>("id"),                            Is.EqualTo(1));
                        Assert.That(sampled.Select(value => value.Value<String>("measurand")),    Is.EqualTo(new[] { "Energy.Active.Import.Register", "Power.Active.Import" }));
                        Assert.That(sampled.Select(value => value.Value<String>("context")),      Is.All.EqualTo("Sample.Periodic"));
                        Assert.That(sampled[0].Value<Decimal>("value"),                            Is.EqualTo(reading.Imported_Wh), "the energy is not the meter's");
                        Assert.That(sampled[0]["unitOfMeasure"]?.Value<String>("unit"),           Is.EqualTo("Wh"));
                        Assert.That(sampled[1]["unitOfMeasure"]?.Value<String>("unit"),           Is.EqualTo("W"));

                    }

                });

            }
            else
            {

                Assert.Multiple(() => {

                    foreach (var sample in samples)
                    {

                        var sampled = (sample["meterValue"]![0]!["sampledValue"] as JArray)!.OfType<JObject>().ToArray();

                        Assert.That(sample.Value<Int64>("transactionId"),                          Is.EqualTo(4711));
                        Assert.That(sample.Value<Int32>("connectorId"),                            Is.EqualTo(1));
                        Assert.That(sampled.Select(value => value.Value<String>("measurand")),    Is.EqualTo(new[] { "Energy.Active.Import.Register", "Power.Active.Import" }));
                        Assert.That(sampled.Select(value => value.Value<String>("context")),      Is.All.EqualTo("Sample.Periodic"));
                        Assert.That(Decimal.Parse(sampled[0].Value<String>("value")!, CultureInfo.InvariantCulture),
                                                                                                   Is.EqualTo(reading.Imported_Wh), "the energy is not the meter's");
                        Assert.That(sampled[0].Value<String>("unit"),                              Is.EqualTo("Wh"));
                        Assert.That(sampled[1].Value<String>("unit"),                              Is.EqualTo("W"));

                    }

                });

            }

            // The transaction ends: nothing of the meter after its end.
            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out error), Is.True, error);

            await Until(() => Version == "2.1"
                                  ? csms.Requests("TransactionEvent").Any(request => request[3]?.Value<String>("eventType") == "Ended")
                                  : csms.Requests("StopTransaction").Length >= 1,
                        "the CSMS was not told the transaction ended");

            var atTheEnd = SamplesAt(csms, Version).Length;

            await Task.Delay(TimeSpan.FromSeconds(2.5));

            Assert.That(SamplesAt(csms, Version).Length, Is.EqualTo(atTheEnd), "the CSMS was told the meter after the transaction ended");

        }

        #endregion

        #region WhatTheStationIsSet_IsWhatEitherVersionReads(Version)

        /// <summary>
        /// One setting, whichever way it is said: what the API set is what
        /// GetVariables (2.1) and GetConfiguration (1.6) read.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task WhatTheStationIsSet_IsWhatEitherVersionReads(String Version)
        {

            await using var csms = await RegisteredAndMetered(Version);

            Assert.That(Station.TryUpdateMeterValues(JObject.Parse("""{"interval":30,"measurands":"Voltage,energy.active.import.register"}"""), out var error, out _),
                        Is.True, error);

            var (interval, measurands) = await ReadOverOCPP(csms, Version, "read-1");

            Assert.Multiple(() => {
                Assert.That(interval,    Is.EqualTo("30"));
                Assert.That(measurands,  Is.EqualTo("Voltage,Energy.Active.Import.Register"), "not in the order given, or not as OCPP spells it");
            });

        }

        #endregion

        #region WhatIsNone_IsRefusedOverOCPP_AndChangesNothing(Version)

        /// <summary>
        /// An interval that is none and a measurand the station does not
        /// measure are refused - and so is what the station only says.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task WhatIsNone_IsRefusedOverOCPP_AndChangesNothing(String Version)
        {

            await using var csms = await RegisteredAndMetered(Version);

            var negative = await SetOverOCPP(csms, Version, "set-1", "-1",     "SoC");
            var tooLong  = await SetOverOCPP(csms, Version, "set-2", "86401",  "Energy.Active.Import.Register,Bogus");

            var readOnly = Version == "2.1"
                               ? ((await AnswerTo(csms, "set-3", "SetVariables",
                                                  JObject.Parse("""{"setVariableData":[{"attributeValue":"Voltage","component":{"name":"SampledDataCtrlr"},"variable":{"name":"TxStartedMeasurands"}}]}""")))
                                      ["setVariableResult"] as JArray)?[0]?["attributeStatus"]?.Value<String>()
                               : (await AnswerTo(csms, "set-3", "ChangeConfiguration",
                                                 new JObject(new JProperty("key", "MeterValuesSampledDataMaxLength"), new JProperty("value", "9"))))
                                      .Value<String>("status");

            Assert.Multiple(() => {
                Assert.That(negative.Interval,              Is.EqualTo("Rejected"));
                Assert.That(negative.Measurands,            Is.EqualTo("Rejected"));
                Assert.That(tooLong.Interval,               Is.EqualTo("Rejected"));
                Assert.That(tooLong.Measurands,             Is.EqualTo("Rejected"));
                Assert.That(readOnly,                       Is.EqualTo("Rejected"));
                Assert.That(Station.MeterValuesInterval_s,  Is.Zero);
                Assert.That(Station.MeterValuesMeasurands,  Is.EqualTo(new[] { "Energy.Active.Import.Register" }));
                Assert.That(MeterValuesInTheFile(),         Is.Null, "something was written to the file");
            });

        }

        #endregion

        #region TheMeterValues_AreCopiedToAnObserver_InTheVersionItSpeaks(OwnerVersion)

        /// <summary>
        /// A second back end, an observer of the other version, is told copies
        /// of the transactions (Node-Connections-Concept.md, section 3.6.10):
        /// the samples of the meter as well - the MeterValues of OCPP 1.6 with
        /// the transactionId its StartTransaction got, TransactionEvents
        /// "Updated" of OCPP 2.1 counted on from its own "Started".
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task TheMeterValues_AreCopiedToAnObserver_InTheVersionItSpeaks(String OwnerVersion)
        {

            var secondVersion = OwnerVersion == "2.1" ? "1.6" : "2.1";

            await using var csms    = await RegisteredAndMetered(OwnerVersion);
            await using var second  = new CSMS { NextTransactionId = 815 };

            Assert.That(Station.Connections.TryAddConnection(I18NString.Create($"An observer of OCPP {secondVersion}"), URL.Parse($"ws://127.0.0.1:{second.Port}/cs001"), "CSMS", true, null, null,
                                                             out var connection, out var error, OCPPVersion: secondVersion),
                        Is.True, error);

            _ = Station.SendBootNotifications();

            await Until(() => Station.RegistrationJSON()[secondVersion]?["state"]?.Value<String>() == "Accepted",
                        () => $"the station did not register with the observer: {Station.OutboundConnections.GetValueOrDefault(connection!)}, {Station.RegistrationJSON().ToString(Formatting.None)}");

            Assert.That(Station.Connections.PeerOf(connection!)?.Role, Is.EqualTo(cloud.charging.open.protocols.WWCP.Node.Connections.PeerRole.Observer));

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out error), Is.True, error);

            await Until(() => csms.  Requests(OwnerVersion  == "2.1" ? "TransactionEvent" : "StartTransaction").Length >= 1, "the CSMS was not told the transaction began");
            await Until(() => second.Requests(secondVersion == "2.1" ? "TransactionEvent" : "StartTransaction").Length >= 1, "the observer was not told the transaction began");

            var (interval, _) = await SetOverOCPP(csms, OwnerVersion, "set-1", "1", "Energy.Active.Import.Register");

            Assert.That(interval, Is.EqualTo("Accepted"));

            await Until(() => SamplesAt(second, secondVersion).Length >= 2 && SamplesAt(csms, OwnerVersion).Length >= 2,
                        () => $"the observer was not told the meter twice: {String.Join(", ", second.Received.Select(message => message.ToString(Formatting.None)))}");

            var samples = SamplesAt(second, secondVersion);

            Assert.Multiple(() => {

                if (secondVersion == "2.1")
                {

                    var started = (JObject) second.Requests("TransactionEvent")[0][3];

                    Assert.That(started.Value<String>("eventType"),                                Is.EqualTo("Started"));
                    Assert.That(samples.Select(sample => sample.Value<Int32>("seqNo")),
                                Is.EqualTo(Enumerable.Range(started.Value<Int32>("seqNo") + 1, samples.Length)),
                                "the observer's samples are not counted on from its start");
                    Assert.That(samples.Select(sample => sample["transactionInfo"]?.Value<String>("transactionId")),
                                Is.All.EqualTo(started["transactionInfo"]?.Value<String>("transactionId")));

                }
                else
                    Assert.That(samples.Select(sample => sample.Value<Int64>("transactionId")), Is.All.EqualTo(815),
                                "the observer's MeterValues do not carry the id its StartTransaction got");

                foreach (var sample in samples)
                    Assert.That((sample["meterValue"]![0]!["sampledValue"] as JArray)!.OfType<JObject>().Select(value => value.Value<String>("measurand")),
                                Is.EqualTo(new[] { "Energy.Active.Import.Register" }));

            });

            // The end, to both: nothing of the meter after it.
            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out error), Is.True, error);

            await Until(() => secondVersion == "2.1"
                                  ? second.Requests("TransactionEvent").Any(request => request[3]?.Value<String>("eventType") == "Ended")
                                  : second.Requests("StopTransaction").Length >= 1,
                        "the observer was not told the transaction ended");

            var atTheEnd = SamplesAt(second, secondVersion).Length;

            await Task.Delay(TimeSpan.FromSeconds(2.5));

            Assert.That(SamplesAt(second, secondVersion).Length, Is.EqualTo(atTheEnd), "the observer was told the meter after the transaction ended");

        }

        #endregion

        #region TheMeterValuesAreReadByWhoReadsTheMeters_AndChangedByTheInstaller()

        /// <summary>
        /// GET and PUT /api/v1/configuration/meterValues: read by whoever reads
        /// the meters, changed by whoever may change how they are read - which
        /// the operator may not.
        /// </summary>
        [Test]
        public async Task TheMeterValuesAreReadByWhoReadsTheMeters_AndChangedByTheInstaller()
        {

            using var http = await SignedIn();

            var read = await GetJSON(http, "api/v1/configuration/meterValues");

            Assert.Multiple(() => {
                Assert.That(read.Value<Int32>("interval"),     Is.Zero);
                Assert.That(read["measurands"]!.ToObject<String[]>(), Is.EqualTo(new[] { "Energy.Active.Import.Register" }));
                Assert.That(read["supported"]!. ToObject<String[]>(), Does.Contain("Power.Active.Import").And.Contain("Voltage"));
                Assert.That(read.Value<Int32>("maxInterval"),  Is.EqualTo(86400));
            });

            var saved = await http.PutAsync("api/v1/configuration/meterValues",
                                            JSONBody(new JProperty("interval",    60),
                                                     new JProperty("measurands",  new JArray("Energy.Active.Import.Register", "Current.Import"))));

            Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK), await saved.Content.ReadAsStringAsync());

            var refused = await http.PutAsync("api/v1/configuration/meterValues", JSONBody(new JProperty("interval", 86401)));

            Assert.Multiple(async () => {
                Assert.That(refused.StatusCode,                Is.EqualTo(HttpStatusCode.BadRequest));
                Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("interval"));
                Assert.That(Station.MeterValuesInterval_s,     Is.EqualTo(60));
                Assert.That(Station.MeterValuesMeasurands,     Is.EqualTo(new[] { "Energy.Active.Import.Register", "Current.Import" }));
                Assert.That(MeterValuesInTheFile()?.Value<Int32>("interval"), Is.EqualTo(60), "the setting is not in the file");
            });

            await Become("cpo", "systemadmin");

            var byTheOperator = await http.PutAsync("api/v1/configuration/meterValues", JSONBody(new JProperty("interval", 5)));

            Assert.Multiple(async () => {
                Assert.That(byTheOperator.StatusCode,          Is.EqualTo(HttpStatusCode.Forbidden));
                Assert.That(Station.MeterValuesInterval_s,     Is.EqualTo(60));
                Assert.That((await GetJSON(http, "api/v1/configuration/meterValues")).Value<Int32>("interval"), Is.EqualTo(60), "the operator may not read it");
            });

        }

        #endregion

        #region TheConsoleSaysAndChangesTheMeterValues()

        [Test]
        public async Task TheConsoleSaysAndChangesTheMeterValues()
        {

            var cli = new CommandLine.StationCLI(Station);

            async Task<String> Typed(params String[] Arguments)
                => String.Join("\n", await new CommandLine.MeterValuesCommand(cli).Execute([ CommandLine.MeterValuesCommand.CommandName, .. Arguments ], CancellationToken.None));

            Assert.That(await Typed(), Does.Contain("interval:    0 - no meter values").And.Contain("measurands:  Energy.Active.Import.Register"));

            Assert.That(await Typed("interval", "15"),                     Does.Contain("interval:    15 s"));
            Assert.That(await Typed("measurands", "Voltage,Frequency"),    Does.Contain("measurands:  Voltage,Frequency"));
            Assert.That(await Typed("measurands", "SoC"),                  Does.Contain("SoC"));
            Assert.That(await Typed("interval"),                           Does.StartWith("Usage: metervalues"));

            Assert.Multiple(() => {
                Assert.That(Station.MeterValuesInterval_s,  Is.EqualTo(15));
                Assert.That(Station.MeterValuesMeasurands,  Is.EqualTo(new[] { "Voltage", "Frequency" }));
            });

        }

        #endregion

        #region TheMeterValuesInTheFile_AreTheStationsFromTheStart()

        [Test]
        public async Task TheMeterValuesInTheFile_AreTheStationsFromTheStart()
        {

            var directory = TestStations.TemporaryDirectory("tests");

            try
            {

                var configuration = Configuration;
                configuration["meterValues"] = JObject.Parse("""{"interval":"120","measurands":["Power.Active.Import"]}""");

                await using var station = await TestPorts.StartedOnFreshPorts(() => TestStations.New(directory, configuration));

                Assert.Multiple(() => {
                    Assert.That(station.MeterValuesInterval_s,  Is.EqualTo(120));
                    Assert.That(station.MeterValuesMeasurands,  Is.EqualTo(new[] { "Power.Active.Import" }));
                });

                configuration["meterValues"] = JObject.Parse("""{"interval":-5}""");

                Assert.That(cloud.charging.open.ChargingStation.Configuration.StationConfiguration.TryParse(configuration, out _, out var error), Is.False);
                Assert.That(error, Does.Contain("interval"));

            }
            finally
            {
                TestStations.Remove(directory);
            }

        }

        #endregion

    }

}
