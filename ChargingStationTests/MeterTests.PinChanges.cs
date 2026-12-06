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

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

using URL        = org.GraphDefined.Vanaheimr.Hermod.HTTP.URL;
using I18NString = org.GraphDefined.Vanaheimr.Illias.I18NString;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A change of what a meter's certificate is held to that the CSMS did not
    /// make is told to it as ReconfigurationOfSecurityParameters, naming the
    /// EVSE and who made it: on the meters page, on the connections page for
    /// a meter read over wss://, and in a file by hand - found changed at
    /// the next start, in the configuration file when a save takes it over,
    /// in the file of the connections on a reload (white paper "Secure
    /// Modbus", section 9.1).
    /// </summary>
    public partial class MeterTests
    {

        #region (helpers) Reconfigurations(Station) / MeterEntry(EVSE, Port, Pin) / WSSMeter(Pins)

        private const String  WSSMeterURL  = "wss://meter.example.org:8443/modbus";

        private static readonly String  PinA  = new ('a', 64);
        private static readonly String  PinB  = new ('b', 64);

        /// <summary>
        /// The techInfo of every ReconfigurationOfSecurityParameters waiting for
        /// the CSMS of OCPP 2.1 of the given station.
        /// </summary>
        private static String[] Reconfigurations(ChargingStation Station)

            => [.. Station.OCPPv2_1Node.OfflineQueue.Pending.Where (message => message.Kind == "SecurityEventNotification" &&
                                                                               message.Payload.Value<String>("type") == "ReconfigurationOfSecurityParameters").
                                                             Select(message => message.Payload.Value<String>("techInfo") ?? "")];

        /// <summary>
        /// What the station keeps of what its meters are held to; empty while
        /// there is nothing, or while it is being put in place.
        /// </summary>
        private static String HeldMetersFile(String Directory)
        {
            try
            {
                return File.ReadAllText(Path.Combine(Directory, ChargingStation.HeldMetersFileName));
            }
            catch (IOException)
            {
                return "";
            }
        }

        private static JObject MeterEntry(Byte EVSE, IPPort Port, String Pin)

            => new (new JProperty("evse",                    EVSE),
                    new JProperty("host",                    "127.0.0.1"),
                    new JProperty("port",                    Port.ToUInt16()),
                    new JProperty("certificateFingerprint",  Pin));

        /// <summary>
        /// The meter of EVSE 1 read over a connection to wss://, held to the
        /// given pins - and the connection's id.
        /// </summary>
        private async Task<String> WSSMeter(ServerPins? Pins)
        {

            Assert.That(Station.Connections.TryAddConnection(I18NString.Create("The meter of EVSE 1"), URL.Parse(WSSMeterURL), "EnergyMeter", false, null, null,
                                                             out var id, out var error,
                                                             Pins: Pins is null ? null : new ServerPinsChange(Pins)),
                        Is.True, error);

            var (success, saidWhy, _) = await Station.UpdateMeterConfiguration(new JObject(
                                                                                   new JProperty("evse",  1),
                                                                                   new JProperty("url",   WSSMeterURL),
                                                                                   new JProperty("unit",  1)
                                                                               ));

            Assert.That(success, Is.True, saidWhy);

            return id!;

        }

        #endregion


        #region APinChangedInTheFileWhileStopped_IsToldAtTheNextStart()

        /// <summary>
        /// A first start tells nothing: there is nothing it could have changed
        /// from. A pin changed in the file while the station was stopped is told
        /// at its next start, as the file's.
        /// </summary>
        [Test]
        public async Task APinChangedInTheFileWhileStopped_IsToldAtTheNextStart()
        {

            var directory = TestStations.TemporaryDirectory("tests");

            try
            {

                var configuration = Configuration;
                configuration["meters"] = new JArray(MeterEntry(2, meterB.Port, PinA));

                await using (var first = await TestPorts.StartedOnFreshPorts(() => TestStations.New(directory, configuration)))
                {
                    Assert.That(Reconfigurations(first), Is.Empty, "a first start told what its meters are held to");
                }

                Assert.That(File.Exists(Path.Combine(directory, ChargingStation.HeldMetersFileName)), Is.True, "what the meters are held to was not kept");

                configuration["meters"] = new JArray(MeterEntry(2, meterB.Port, PinB));

                await using var second = await TestPorts.StartedOnFreshPorts(() => TestStations.New(directory, configuration));

                var told = Reconfigurations(second);

                Assert.That(told, Has.Length.EqualTo(1), String.Join(" | ", told));
                Assert.That(told[0], Does.StartWith($"EVSE 2 (127.0.0.1:{meterB.Port}): held to ").
                                      And.Contain(PinB).
                                      And.EndWith("(by file)"));

            }
            finally
            {
                TestStations.Remove(directory);
            }

        }

        #endregion

        #region APinLearnedOnFirstUse_IsNotToldAsTheFilesAtTheNextStart()

        /// <summary>
        /// A pin learned on first use is told once, as learned - and kept as
        /// what the meter is held to, so that the next start does not take it
        /// for a change somebody made in the file.
        /// </summary>
        [Test]
        public async Task APinLearnedOnFirstUse_IsNotToldAsTheFilesAtTheNextStart()
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port, new JProperty("trustOnFirstUse", "certificate"));

            await Until(() => EntryInTheFile(1)?.Value<String>("certificateFingerprint") is not null, "nothing was learned: " + EntryInTheFile(1));
            await Until(() => HeldMetersFile(Directory).Contains(MetersCertificate(), StringComparison.OrdinalIgnoreCase),
                        () => "the pin learned is not kept as what the meter is held to: " + HeldMetersFile(Directory));

            var directory = TestStations.TemporaryDirectory("tests");

            try
            {

                System.IO.Directory.CreateDirectory(directory);
                File.Copy(Path.Combine(Directory, ChargingStation.HeldMetersFileName), Path.Combine(directory, ChargingStation.HeldMetersFileName));

                var configuration = Configuration;
                configuration["meters"] = new JArray(EntryInTheFile(1)!);

                await using var next = await TestPorts.StartedOnFreshPorts(() => TestStations.New(directory, configuration));

                Assert.That(Reconfigurations(next), Is.Empty, "a pin learned on first use was told as a change somebody made");

            }
            finally
            {
                TestStations.Remove(directory);
            }

        }

        #endregion

        #region AHandEditOfAnotherMeter_IsToldAsTheFiles_WhenAPageSaveTakesItOver()

        /// <summary>
        /// A save on the meters page takes over what somebody changed in the
        /// file meanwhile: the meter it saved is told as the page's, another one
        /// changed by hand as the file's.
        /// </summary>
        [Test]
        public async Task AHandEditOfAnotherMeter_IsToldAsTheFiles_WhenAPageSaveTakesItOver()
        {

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port, new JProperty("certificateFingerprint", PinA));
            await ReadTheMeterOf(2, "127.0.0.1", meterB.Port, new JProperty("certificateFingerprint", PinA));

            var told  = SecurityEventsTold().Length;

            var file  = Path.Combine(Directory, "configuration.json");
            var json  = JObject.Parse(File.ReadAllText(file));

            (json["meters"] as JArray)!.OfType<JObject>().Single(entry => entry.Value<Byte>("evse") == 2)["certificateFingerprint"] = PinB;

            File.WriteAllText(file, json.ToString());

            var (success, error, _) = await Station.UpdateMeterConfiguration(MeterEntry(1, meterA.Port, PinB), default, ChangeOrigin.Web("root"));

            Assert.That(success, Is.True, error);

            var news = SecurityEventsTold().Skip(told).Where(one => one.Type == "ReconfigurationOfSecurityParameters").Select(one => one.TechInfo ?? "").ToArray();

            Assert.Multiple(() => {
                Assert.That(news, Has.Length.EqualTo(2), String.Join(" | ", news));
                Assert.That(news, Has.One.StartsWith($"EVSE 1 (127.0.0.1:{meterA.Port}): held to ").And.Contain(PinB).And.EndsWith("(by web:root)"));
                Assert.That(news, Has.One.StartsWith($"EVSE 2 (127.0.0.1:{meterB.Port}): held to ").And.Contain(PinB).And.EndsWith("(by file)"));
            });

        }

        #endregion

        #region APinChangedOnTheConnectionsPage_IsToldNamingTheEVSE()

        /// <summary>
        /// The pins of a meter read over wss:// changed on the connections page
        /// are told as the account's, naming the EVSE; a save of the connection
        /// that leaves them as they are tells nothing.
        /// </summary>
        [Test]
        public async Task APinChangedOnTheConnectionsPage_IsToldNamingTheEVSE()
        {

            var id    = await WSSMeter(null);
            var told  = SecurityEventsTold().Length;

            using var http = await SignedIn();

            JObject Connection(JObject? Pins)
            {

                var json = new JObject(new JProperty("id",              id),
                                       new JProperty("description",     new JObject(new JProperty("en", "The meter of EVSE 1"))),
                                       new JProperty("url",             WSSMeterURL),
                                       new JProperty("connectionType",  "EnergyMeter"),
                                       new JProperty("autoConnect",     false));

                if (Pins is not null)
                    json.Add(new JProperty("pins", Pins));

                return json;

            }

            var pinned  = await http.PostAsync("api/v1/configuration/connections/update",
                                               new StringContent(Connection(new JObject(new JProperty("rootFingerprint", PinA))).ToString(), System.Text.Encoding.UTF8, "application/json"));

            Assert.That(pinned.IsSuccessStatusCode, Is.True, await pinned.Content.ReadAsStringAsync());

            var again   = await http.PostAsync("api/v1/configuration/connections/update",
                                               new StringContent(Connection(null).ToString(), System.Text.Encoding.UTF8, "application/json"));

            Assert.That(again.IsSuccessStatusCode, Is.True, await again.Content.ReadAsStringAsync());

            var news = SecurityEventsTold().Skip(told).Where(one => one.Type == "ReconfigurationOfSecurityParameters").Select(one => one.TechInfo ?? "").ToArray();

            Assert.That(news, Has.Length.EqualTo(1), String.Join(" | ", news));
            Assert.That(news[0], Does.StartWith("EVSE 1 (meter.example.org): held to ").
                                 And.Contain(PinA).
                                 And.EndWith($"(by web:{ChargingStation.DefaultAdminUser})"));

        }

        #endregion

        #region APinChangedInTheConnectionsFile_IsToldOnAReload()

        /// <summary>
        /// 'systemctl reload' reads the file of the connections again - of the
        /// store the station made itself - and the pins of a meter read over
        /// wss:// a hand changed there are told, as the file's.
        /// </summary>
        [Test]
        public async Task APinChangedInTheConnectionsFile_IsToldOnAReload()
        {

            var id    = await WSSMeter(new ServerPins([ PinA ], []));
            var told  = SecurityEventsTold().Length;

            var file  = Path.Combine(Station.Connections.Path, File.Exists(Path.Combine(Station.Connections.Path, ConnectionStore.PeersFileName))
                                                                   ? ConnectionStore.PeersFileName
                                                                   : ConnectionStore.ConnectionsFileName);
            var json  = JToken.Parse(File.ReadAllText(file));

            json.SelectTokens("$..*").OfType<JObject>().Single(entry => entry.Value<String>("id") == id && entry["url"] is not null)
                [ConnectionEntry.PinsKey] = new JObject(new JProperty("certificateFingerprint", PinB));

            File.WriteAllText(file, json.ToString());

            await Station.Reload();

            var news = SecurityEventsTold().Skip(told).Where(one => one.Type == "ReconfigurationOfSecurityParameters").Select(one => one.TechInfo ?? "").ToArray();

            Assert.Multiple(() => {
                Assert.That(Station.Connections.CopyOf(id)!.Pins?.Certificates,  Is.EqualTo(new[] { PinB }), "the reload did not read the connections again");
                Assert.That(news,                                                 Has.Length.EqualTo(1), String.Join(" | ", news));
                Assert.That(news.FirstOrDefault(),                                Does.StartWith("EVSE 1 (meter.example.org): held to ").
                                                                                  And.Contain(PinB).
                                                                                  And.EndWith("(by file)"));
            });

        }

        #endregion

        #region APinChangedInTheConnectionsFileWhileStopped_IsToldAtTheNextStart()

        /// <summary>
        /// The pins of a meter read over wss:// changed by hand in the file of
        /// the connections while the station was stopped are told at its next
        /// start, as the file's.
        /// </summary>
        [Test]
        public async Task APinChangedInTheConnectionsFileWhileStopped_IsToldAtTheNextStart()
        {

            var directory = TestStations.TemporaryDirectory("tests");

            try
            {

                var configuration = Configuration;
                configuration["meters"] = new JArray(new JObject(new JProperty("evse", 1), new JProperty("url", WSSMeterURL), new JProperty("unit", 1)));

                String? id = null;

                await using (var first = await TestPorts.StartedOnFreshPorts(() => TestStations.New(directory, configuration)))
                {

                    Assert.That(first.Connections.TryAddConnection(I18NString.Create("The meter of EVSE 1"), URL.Parse(WSSMeterURL), "EnergyMeter", false, null, null,
                                                                   out id, out var error,
                                                                   Pins: new ServerPinsChange(new ServerPins([ PinA ], []))),
                                Is.True, error);

                    Assert.That(Reconfigurations(first), Is.Empty, "a connection written down was told as a change of what its meter is held to");

                }

                var file  = Path.Combine(directory, ConnectionStore.DefaultDirectoryName);
                    file  = Path.Combine(file, File.Exists(Path.Combine(file, ConnectionStore.PeersFileName))
                                                   ? ConnectionStore.PeersFileName
                                                   : ConnectionStore.ConnectionsFileName);
                var json  = JToken.Parse(File.ReadAllText(file));

                json.SelectTokens("$..*").OfType<JObject>().Single(entry => entry.Value<String>("id") == id && entry["url"] is not null)
                    [ConnectionEntry.PinsKey] = new JObject(new JProperty("certificateFingerprint", PinB));

                File.WriteAllText(file, json.ToString());

                await using var second = await TestPorts.StartedOnFreshPorts(() => TestStations.New(directory, configuration));

                var told = Reconfigurations(second);

                Assert.That(told, Has.Length.EqualTo(1), String.Join(" | ", told));
                Assert.That(told[0], Does.StartWith("EVSE 1 (meter.example.org): held to ").
                                      And.Contain(PinB).
                                      And.EndWith("(by file)"));

            }
            finally
            {
                TestStations.Remove(directory);
            }

        }

        #endregion

    }

}
