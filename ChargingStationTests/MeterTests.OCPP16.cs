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

using System.Text;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using cloud.charging.open.ChargingStation.Meters;

using I18NString  = org.GraphDefined.Vanaheimr.Illias.I18NString;
using URL         = org.GraphDefined.Vanaheimr.Hermod.HTTP.URL;
using CSMS        = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// What a signed session is over OCPP 1.6 beyond its document: the public
    /// key of the meter, after the OCA paper "Signed Meter Values in OCPP"
    /// (v1.0, 2025-02-10) - with the signed value, and as MeterPublicKey1,
    /// 2, ... -, and the tariff text it begins with, from the default tariff a
    /// CSMS gives with the SetDefaultTariff of OCPP 2.1 as a message of its
    /// own.
    /// </summary>
    public partial class MeterTests
    {

        #region (private) RegisteredOverOCPP16(CSMS)

        private async Task RegisteredOverOCPP16(CSMS CSMS)
        {

            Assert.That(Station.Connections.TryAddConnection(I18NString.Create("A CSMS of OCPP 1.6"), URL.Parse($"ws://127.0.0.1:{CSMS.Port}/cs001"), "CSMS", true, null, null,
                                                             out var connection, out var error, OCPPVersion: "1.6"),
                        Is.True, error);

            _ = Station.SendBootNotifications();

            await Until(() => Station.RegistrationJSON()["1.6"]?["state"]?.Value<String>() == "Accepted",
                        () => $"the station did not register: {Station.OutboundConnections.GetValueOrDefault(connection!)}");

        }

        #endregion

        #region (private) ConfigurationOf(CSMS, Id, Keys)

        private static async Task<Dictionary<String, (String? Value, Boolean ReadOnly)>> ConfigurationOf(CSMS CSMS, String Id, params String[] Keys)
        {

            var answer = await AnswerTo(CSMS, Id, "GetConfiguration", new JObject(new JProperty("key", new JArray(Keys))));

            return (answer["configurationKey"] as JArray ?? []).
                       OfType<JObject>().
                       ToDictionary(key => key.Value<String>("key")!,
                                    key => (key.Value<String>("value"), key.Value<Boolean>("readonly")));

        }

        #endregion

        #region (private static) OCAKey(Hex)

        /// <summary>
        /// A public key as the OCA paper encodes it: "oca:base16:asn1:" and the
        /// key as hex, in base64.
        /// </summary>
        private static String OCAKey(String Hex)
            => Convert.ToBase64String(Encoding.UTF8.GetBytes("oca:base16:asn1:" + Hex));

        #endregion


        #region OverOCPP16_TheMetersKey_GoesWithTheSignedValue_AndIsAConfigurationKey()

        /// <summary>
        /// Over OCPP 1.6 the signed value of a session is the SignedMeterValueType
        /// of OCPP 2.x as JSON, its public key as the OCA paper encodes it; the
        /// key of the meter of each EVSE is MeterPublicKey1, 2, ..., read only,
        /// empty while the meter signed nothing. PublicKeyWithSignedMeterValue
        /// Never leaves it out of the signed value, and is kept in the
        /// configuration file.
        /// </summary>
        [Test]
        public async Task OverOCPP16_TheMetersKey_GoesWithTheSignedValue_AndIsAConfigurationKey()
        {

            var signer = new SigningMeter();

            await using var meter  = await MeterOnTheBench.Serving(pki, signer);
            await using var csms   = new CSMS();

            await SignedBy(meter);
            await RegisteredOverOCPP16(csms);

            var before = await ConfigurationOf(csms, "k1", "MeterPublicKey1", "PublicKeyWithSignedMeterValue");

            Assert.Multiple(() => {
                Assert.That(before.GetValueOrDefault("MeterPublicKey1"),                Is.EqualTo(("", true)),                    "a key before the meter signed anything");
                Assert.That(before.GetValueOrDefault("PublicKeyWithSignedMeterValue"),  Is.EqualTo(("OncePerTransaction", false)));
            });

            async Task<JObject> ASignedSession(Int32 Stops)
            {

                Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out var error), Is.True, error);
                await Until(() => Latest()?.State == SignedSessionState.Running, "the meter was not told the session began: " + Latest()?.ToJSON());
                Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out error), Is.True, error);
                await Until(() => Latest()?.State == SignedSessionState.Signed, "the session was not signed: " + Latest()?.ToJSON());
                await Until(() => csms.Requests("StopTransaction").Length >= Stops, "the CSMS was not told the transaction stopped");

                var sampled = csms.Requests("StopTransaction")[Stops - 1][3]?["transactionData"]?[0]?["sampledValue"]?[0] as JObject;

                Assert.That(sampled?.Value<String>("format"), Is.EqualTo("SignedData"));

                return JObject.Parse(sampled!.Value<String>("value")!);

            }

            var first = await ASignedSession(1);

            Assert.Multiple(() => {
                Assert.That(Encoding.UTF8.GetString(Convert.FromBase64String(first.Value<String>("signedMeterData")!)),  Is.EqualTo(Latest()!.Document));
                Assert.That(first.Value<String>("encodingMethod"),                                                       Is.EqualTo("OCMF"));
                Assert.That(first.Value<String>("signingMethod"),                                                        Is.EqualTo(""));
                Assert.That(Encoding.UTF8.GetString(Convert.FromBase64String(first.Value<String>("publicKey")!)),        Is.EqualTo("oca:base16:asn1:" + SigningMeter.PublicKey).IgnoreCase);
            });

            var after = await ConfigurationOf(csms, "k2", "MeterPublicKey1");

            Assert.That(after.GetValueOrDefault("MeterPublicKey1").Value, Is.EqualTo(OCAKey(SigningMeter.PublicKey)).IgnoreCase);

            // Read only; and only what the paper names.
            var meterKey  = await AnswerTo(csms, "c1", "ChangeConfiguration", new JObject(new JProperty("key", "MeterPublicKey1"),               new JProperty("value", "x")));
            var sometimes = await AnswerTo(csms, "c2", "ChangeConfiguration", new JObject(new JProperty("key", "PublicKeyWithSignedMeterValue"), new JProperty("value", "Sometimes")));
            var never     = await AnswerTo(csms, "c3", "ChangeConfiguration", new JObject(new JProperty("key", "PublicKeyWithSignedMeterValue"), new JProperty("value", "never")));

            Assert.Multiple(() => {
                Assert.That(meterKey. Value<String>("status"),                           Is.EqualTo("Rejected"));
                Assert.That(sometimes.Value<String>("status"),                           Is.EqualTo("Rejected"));
                Assert.That(never.    Value<String>("status"),                           Is.EqualTo("Accepted"));
                Assert.That(Station.MeterPublicKeyWith,                                  Is.EqualTo("Never"));
                Assert.That(Station.MeterValuesJSON().Value<String>("publicKey"),       Is.EqualTo("Never"));
                Assert.That(MeterValuesInTheFile()?.Value<String>("publicKey"),         Is.EqualTo("Never"), "not kept in the configuration file");
            });

            var second = await ASignedSession(2);

            Assert.That(second.Value<String>("publicKey"), Is.EqualTo(""), "a key with Never");

        }

        #endregion

        #region OverOCPP16_TheDefaultTariff_IsTheTextASessionBeginsWith()

        /// <summary>
        /// The SetDefaultTariff of OCPP 2.1 as a message of its own of OCPP 1.6:
        /// the EVSE by its connector id, the tariff of OCPP 2.1. A session begun
        /// after it begins with its text; one for a connector the station does
        /// not have is refused, its status info as OCPP 1.6 has it.
        /// </summary>
        [Test]
        public async Task OverOCPP16_TheDefaultTariff_IsTheTextASessionBeginsWith()
        {

            var signer = new SigningMeter();

            await using var meter  = await MeterOnTheBench.Serving(pki, signer);
            await using var csms   = new CSMS();

            await SignedBy(meter);
            await RegisteredOverOCPP16(csms);

            var unknown = await AnswerTo(csms, "t1", "SetDefaultTariff", new JObject(new JProperty("connectorId", 7), new JProperty("tariff", Given("CHEAP@1").ToJSON())));
            var given   = await AnswerTo(csms, "t2", "SetDefaultTariff", new JObject(new JProperty("connectorId", 1), new JProperty("tariff", Given("CHEAP@1").ToJSON())));

            Assert.Multiple(() => {
                Assert.That(unknown["status"]?.Value<String>(),                         Is.EqualTo("Rejected"));
                Assert.That(unknown["statusInfo"]?["reasonCode"]?.Value<String>(),      Is.EqualTo("UnknownEvse"));
                Assert.That(given  ["status"]?.Value<String>(),                         Is.EqualTo("Accepted"));
                Assert.That(Station.DefaultTariffOf(1)?.Id.ToString(),                  Is.EqualTo("CHEAP@1"));
            });

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out var error), Is.True, error);
            await Until(() => Latest()?.State == SignedSessionState.Running, "the meter was not told the session began: " + Latest()?.ToJSON());

            Assert.That(Latest()!.TariffText, Is.EqualTo("001;EUR;0;40;0;0"));

        }

        #endregion

    }

}
