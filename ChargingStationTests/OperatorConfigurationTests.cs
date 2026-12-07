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

using System.Net;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using cloud.charging.open.ChargingStation.CommandLine;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// Who runs the station, the "operator" section, changed at the JSON API
    /// and at the console: its name, its language, its party id and its
    /// country - those given, null taking one away, written to the file first
    /// and taken at once; refused where the file would refuse them, and where
    /// they are the logo, the providers or "offlineCards", which are not
    /// changed there.
    /// </summary>
    [TestFixture]
    public class OperatorConfigurationTests : AChargingStationTests
    {

        #region Configuration

        /// <summary>
        /// A station of GraphDefined, speaking German, with one provider and
        /// an EVSE with an id in the roaming networks - and no party id, so
        /// that it starts no charge on a ticket by itself.
        /// </summary>
        protected override JObject Configuration
        {
            get
            {

                var configuration = TestStations.Offline;

                configuration.Add(new JProperty("operator", new JObject(
                    new JProperty("name",      "GraphDefined"),
                    new JProperty("language",  "de"),
                    new JProperty("emps",      new JArray(new JObject(
                        new JProperty("id",             "ionity"),
                        new JProperty("name",           "IONITY"),
                        new JProperty("tokenPrefixes",  new JArray("04A2"))
                    )))
                )));

                configuration.Add(new JProperty("evses", new JArray(new JObject(
                    new JProperty("id",                 1),
                    new JProperty("connectors",         new JArray("sType2")),
                    new JProperty("maxPower_kW",        22.0),
                    new JProperty("operative",          true),
                    new JProperty("physicalReference",  "A"),
                    new JProperty("evseId",             "DE*GEF*E2*1")
                ))));

                return configuration;

            }
        }

        #endregion

        #region (private) File / Put(HTTP, Properties)

        /// <summary>
        /// The configuration file as it is on the disk now.
        /// </summary>
        private JObject File
            => JObject.Parse(System.IO.File.ReadAllText(Path.Combine(Directory, "configuration.json")));

        private static Task<HttpResponseMessage> Put(HttpClient           HTTP,
                                                     params JProperty[]   Properties)

            => HTTP.PutAsync("api/v1/configuration/operator", JSONBody(Properties));

        #endregion


        #region TheOperator_IsShown()

        /// <summary>
        /// GET /api/v1/configuration/operator: the four fields changed there,
        /// the providers and the logo, and why the station starts no charge on
        /// a ticket by itself.
        /// </summary>
        [Test]
        public async Task TheOperator_IsShown()
        {

            using var http  = await SignedIn();

            var shown       = await GetJSON(http, "api/v1/configuration/operator");

            Assert.Multiple(() => {
                Assert.That(shown["name"]?.Value<String>(),                  Is.EqualTo("GraphDefined"));
                Assert.That(shown["language"]?.Value<String>(),              Is.EqualTo("de"));
                Assert.That(shown["partyId"]?.Type,                          Is.EqualTo(JTokenType.Null));
                Assert.That(shown["country"]?.Type,                          Is.EqualTo(JTokenType.Null));
                Assert.That(shown["emps"]?[0]?["id"]?.Value<String>(),       Is.EqualTo("ionity"));
                Assert.That(shown["emps"]?[0]?["tokenPrefixes"]?.Values<String>(), Is.EqualTo(new[] { "04A2" }));
                Assert.That(shown["logo"]?["file"]?.Type,                    Is.EqualTo(JTokenType.Null));
                Assert.That(shown["offlineCards"]?.Value<String>(),          Is.EqualTo("deny"));
                Assert.That(shown["tickets"]?["complete"]?.Value<Boolean>(), Is.False);
                Assert.That(shown["tickets"]?["why"]?.Value<String>(),       Does.Contain("party id"));
            });

        }

        #endregion

        #region AChange_IsWrittenToTheFile_AndTakenAtOnce()

        /// <summary>
        /// A party id and a country given: written to the file, the rest of the
        /// section as it was, and taken at once - the station starts a charge
        /// on a ticket by itself. Null takes the party id away again, and
        /// leaves the country.
        /// </summary>
        [Test]
        public async Task AChange_IsWrittenToTheFile_AndTakenAtOnce()
        {

            using var http  = await SignedIn();

            Assert.That(Station.WhyNoTickets, Is.Not.Null, "a station without a party id starts tickets by itself");

            var response    = await Put(http, new JProperty("partyId", "de*gef"), new JProperty("country", "de"));

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());

            var answered    = JObject.Parse(await response.Content.ReadAsStringAsync());
            var file        = File;

            Assert.Multiple(() => {

                Assert.That(Station.Operator.PartyId,                         Is.EqualTo("DE*GEF"));
                Assert.That(Station.Operator.Country,                         Is.EqualTo("DE"));
                Assert.That(Station.Operator.Name,                            Is.EqualTo("GraphDefined"), "a field not given was changed");
                Assert.That(Station.WhyNoTickets,                             Is.Null, "not taken at once");
                Assert.That(answered["tickets"]?["complete"]?.Value<Boolean>(), Is.True);

                Assert.That(file["operator"]?["partyId"]?.Value<String>(),    Is.EqualTo("DE*GEF"), file.ToString());
                Assert.That(file["operator"]?["country"]?.Value<String>(),    Is.EqualTo("DE"));
                Assert.That(file["operator"]?["name"]?.Value<String>(),       Is.EqualTo("GraphDefined"));
                Assert.That(file["operator"]?["emps"]?[0]?["id"]?.Value<String>(), Is.EqualTo("ionity"), "the providers went from the file");

            });

            response        = await Put(http, new JProperty("partyId", JValue.CreateNull()));

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());

            file            = File;

            Assert.Multiple(() => {
                Assert.That(Station.Operator.PartyId,                         Is.Null);
                Assert.That(Station.Operator.Country,                         Is.EqualTo("DE"), "null took more than the party id");
                Assert.That(Station.WhyNoTickets,                             Does.Contain("party id"));
                Assert.That(((JObject) file["operator"]!).ContainsKey("partyId"), Is.False, file.ToString());
                Assert.That(file["operator"]?["country"]?.Value<String>(),    Is.EqualTo("DE"));
            });

            response        = await Put(http, new JProperty("name", "GraphDefined GmbH"), new JProperty("language", ""));

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());

            Assert.Multiple(() => {
                Assert.That(Station.Operator.Name,      Is.EqualTo("GraphDefined GmbH"));
                Assert.That(Station.Operator.Language,  Is.Null, "an empty language is none");
            });

        }

        #endregion

        #region ARefusedChange_ChangesNothing()

        /// <summary>
        /// A party id or a country that is not one, a field of another type,
        /// and the logo, the providers or "offlineCards": refused with 400,
        /// and nothing changed - in the station nor in the file -, the other
        /// fields of the same request neither.
        /// </summary>
        [Test]
        public async Task ARefusedChange_ChangesNothing()
        {

            using var http  = await SignedIn();

            var before      = File.ToString();

            async Task IsRefused(String What, String Says, params JProperty[] Properties)
            {

                var response = await Put(http, Properties);
                var body     = await response.Content.ReadAsStringAsync();

                Assert.Multiple(() => {
                    Assert.That(response.StatusCode,     Is.EqualTo(HttpStatusCode.BadRequest), $"{What}: {body}");
                    Assert.That(body,                    Does.Contain(Says), What);
                    Assert.That(Station.Operator.Name,   Is.EqualTo("GraphDefined"), $"{What} changed the name");
                    Assert.That(Station.Operator.PartyId, Is.Null, $"{What} set a party id");
                });

            }

            await IsRefused("a party id without its star",   "partyId",       new JProperty("name", "Somebody"), new JProperty("partyId", "DEGEF"));
            await IsRefused("a country of three letters",    "country",       new JProperty("name", "Somebody"), new JProperty("country", "DEU"));
            await IsRefused("a name that is a number",       "name",          new JProperty("name", 5));
            await IsRefused("a name of two lines",           "name",          new JProperty("name", "Graph\nDefined"));
            await IsRefused("a name too long",               "name",          new JProperty("name", new String('x', 61)));
            await IsRefused("a language that is a sentence", "language",      new JProperty("language", "Deutsch bitte"));
            await IsRefused("the providers",                 "emps",          new JProperty("emps", new JArray()));
            await IsRefused("the logo",                      "SFTP",          new JProperty("logo", "https://example.org/logo.svg"));
            await IsRefused("offline cards",                 "offlineCards",  new JProperty("offlineCards", "allow"));
            await IsRefused("a field nobody knows",          "colour",        new JProperty("colour", "red"));

            Assert.Multiple(() => {
                Assert.That(Station.Operator.AllowsOfflineCards,  Is.False);
                Assert.That(File.ToString(),                      Is.EqualTo(before), "a refused change was written");
            });

        }

        #endregion

        #region TheStationId_IsSetAndTakenAway_AndOneThatIsNoneIsRefused()

        /// <summary>
        /// "stationId" - what the challenge the station signs for an app names
        /// it by (white paper "Charging Tickets", section 10.5) - is set as
        /// typed, shown, written to the file and taken away with null; one with
        /// a space, one too long and one that is no text are refused, and
        /// nothing is written.
        /// </summary>
        [Test]
        public async Task TheStationId_IsSetAndTakenAway_AndOneThatIsNoneIsRefused()
        {

            using var http  = await SignedIn();

            var response    = await Put(http, new JProperty("stationId", "DE*GEF*S2-a"));

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());

            var shown       = await GetJSON(http, "api/v1/configuration/operator");

            Assert.Multiple(() => {
                Assert.That(shown["stationId"]?.Value<String>(),             Is.EqualTo("DE*GEF*S2-a"), "not as typed");
                Assert.That(shown["limits"]?["stationId"]?.Value<Int32>(),   Is.EqualTo(48));
                Assert.That(File["operator"]?["stationId"]?.Value<String>(), Is.EqualTo("DE*GEF*S2-a"));
                Assert.That(File["operator"]?["name"]?.Value<String>(),      Is.EqualTo("GraphDefined"), "a field not given was changed");
            });

            var before      = File.ToString();

            foreach (var (what, value) in new (String, JToken)[] {
                                              ("a station id with a space",  "DE*GEF S2"),
                                              ("a station id too long",      new String('S', 49)),
                                              ("a station id that is a number", 5),
                                              ("a station id of two lines",  "DE*GEF\nS2")
                                          })
            {

                response = await Put(http, new JProperty("stationId", value));

                var body = await response.Content.ReadAsStringAsync();

                Assert.Multiple(() => {
                    Assert.That(response.StatusCode,  Is.EqualTo(HttpStatusCode.BadRequest), $"{what}: {body}");
                    Assert.That(body,                 Does.Contain("stationId"), what);
                    Assert.That(File.ToString(),      Is.EqualTo(before), $"{what} was written");
                });

            }

            response        = await Put(http, new JProperty("stationId", JValue.CreateNull()));

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());

            shown           = await GetJSON(http, "api/v1/configuration/operator");

            Assert.Multiple(() => {
                Assert.That(((JObject) File["operator"]!).ContainsKey("stationId"),  Is.False, File.ToString());
                Assert.That(shown["stationId"]?.Type,                                Is.EqualTo(JTokenType.Null));
            });

        }

        #endregion

        #region AReader_SeesTheOperator_ButChangesNothing()

        /// <summary>
        /// GET for whoever may read it; PUT for the operator and above only.
        /// </summary>
        [Test]
        public async Task AReader_SeesTheOperator_ButChangesNothing()
        {

            using var http  = await SignedIn();

            await Become("viewer", "systemadmin");

            var shown       = await GetJSON(http, "api/v1/configuration/operator");

            Assert.That(shown["name"]?.Value<String>(), Is.EqualTo("GraphDefined"));

            var response    = await Put(http, new JProperty("partyId", "DE*GEF"));

            Assert.Multiple(() => {
                Assert.That(response.StatusCode,       Is.EqualTo(HttpStatusCode.Forbidden));
                Assert.That(Station.Operator.PartyId,  Is.Null, "a reader set the party id");
                Assert.That(File["operator"]?["partyId"], Is.Null, "a reader wrote the party id");
            });

        }

        #endregion

        #region TheConsole_ShowsTheOperator_AndSetsIt()

        /// <summary>
        /// "operator" shows who runs the station; "operator set" changes the
        /// fields given, an empty value taking one away, and refuses what the
        /// file would.
        /// </summary>
        [Test]
        public async Task TheConsole_ShowsTheOperator_AndSetsIt()
        {

            Task<String[]> Operator(params String[] Arguments)
                => new OperatorCommand(new StationCLI(Station)).Execute([ OperatorCommand.CommandName, .. Arguments ], CancellationToken.None);

            var shown = await Operator();

            Assert.Multiple(() => {
                Assert.That(shown, Has.Some.EqualTo("name:        GraphDefined"));
                Assert.That(shown, Has.Some.EqualTo("partyId:     none"));
                Assert.That(shown, Has.Some.EqualTo("logo:        none"));
                Assert.That(shown, Has.Some.EqualTo("provider:    ionity - IONITY, cards 04A2"));
                Assert.That(shown, Has.Some.StartsWith("tickets:     none started by itself"));
            });

            Assert.That(shown, Has.Some.EqualTo("stationId:   none"));

            var set = await Operator("set", "partyId=de*gef", "country=DE", "name=GraphDefined GmbH", "stationId=DE*GEF*S2");

            Assert.Multiple(() => {
                Assert.That(set, Has.Some.EqualTo("stationId:   DE*GEF*S2"));
                Assert.That(Station.Operator.PartyId,  Is.EqualTo("DE*GEF"));
                Assert.That(Station.Operator.Name,     Is.EqualTo("GraphDefined GmbH"));
                Assert.That(set, Has.Some.EqualTo("tickets:     started by itself, as DE*GEF in DE"));
                Assert.That(File["operator"]?["partyId"]?.Value<String>(), Is.EqualTo("DE*GEF"));
            });

            await Operator("set", "language=");

            Assert.That(Station.Operator.Language, Is.Null, "an empty value did not take the language away");

            var refused   = await Operator("set", "country=DEU");
            var halfSaid  = await Operator("set");
            var unknown   = await Operator("set", "colour=red");

            Assert.Multiple(() => {
                Assert.That(refused.Single(),          Does.Contain("country"), "the refusal does not say what");
                Assert.That(Station.Operator.Country,  Is.EqualTo("DE"), "a refused country changed something");
                Assert.That(halfSaid.Single(),         Does.StartWith("Usage:"));
                Assert.That(unknown.Single(),          Does.StartWith("Usage:"));
            });

        }

        #endregion

    }

}
