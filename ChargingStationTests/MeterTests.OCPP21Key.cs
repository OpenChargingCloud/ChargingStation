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

using NUnit.Framework;

using Newtonsoft.Json.Linq;

using cloud.charging.open.ChargingStation.Meters;

using CSMS        = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The public key of the meter over OCPP 2.1, as the OCA paper "Signed
    /// Meter Values in OCPP" (v1.0, 2025-02-10) has it there: with the signed
    /// value under OCPPCommCtrlr's PublicKeyWithSignedMeterValue, and as
    /// FiscalMetering's PublicKey at each EVSE.
    /// </summary>
    public partial class MeterTests
    {

        #region (private static) VariableOf(CSMS, Id, Component, EVSE, Variable)

        /// <summary>
        /// A variable as a CSMS of OCPP 2.1 reads it: its status and its value.
        /// </summary>
        private static async Task<(String? Status, String? Value)> VariableOf(CSMS     CSMS,
                                                                             String   Id,
                                                                             String   Component,
                                                                             Int32?   EVSE,
                                                                             String   Variable)
        {

            var component = new JObject(new JProperty("name", Component));

            if (EVSE.HasValue)
                component.Add("evse", new JObject(new JProperty("id", EVSE.Value)));

            var answer = await AnswerTo(CSMS, Id, "GetVariables", new JObject(
                                            new JProperty("getVariableData", new JArray(new JObject(
                                                new JProperty("component",  component),
                                                new JProperty("variable",   new JObject(new JProperty("name", Variable)))
                                            )))
                                        ));

            var result = answer["getVariableResult"]?[0] as JObject;

            return (result?.Value<String>("attributeStatus"), result?.Value<String>("attributeValue"));

        }

        /// <summary>
        /// A variable as a CSMS of OCPP 2.1 sets it: the status of the result.
        /// </summary>
        private static async Task<String?> SetVariableOf(CSMS     CSMS,
                                                         String   Id,
                                                         String   Component,
                                                         Int32?   EVSE,
                                                         String   Variable,
                                                         String   Value)
        {

            var component = new JObject(new JProperty("name", Component));

            if (EVSE.HasValue)
                component.Add("evse", new JObject(new JProperty("id", EVSE.Value)));

            var answer = await AnswerTo(CSMS, Id, "SetVariables", new JObject(
                                            new JProperty("setVariableData", new JArray(new JObject(
                                                new JProperty("component",       component),
                                                new JProperty("variable",        new JObject(new JProperty("name", Variable))),
                                                new JProperty("attributeValue",  Value)
                                            )))
                                        ));

            return answer["setVariableResult"]?[0]?.Value<String>("attributeStatus");

        }

        #endregion


        #region OverOCPP21_TheMetersKey_IsFiscalMeteringsPublicKey_AndGoesAsOCPPCommCtrlrSays()

        /// <summary>
        /// Over OCPP 2.1 the key of the meter of each EVSE is FiscalMetering's
        /// PublicKey there, read only, as the OCA paper encodes it - empty
        /// while the meter signed nothing. OCPPCommCtrlr's
        /// PublicKeyWithSignedMeterValue is the setting OCPP 1.6 names so:
        /// Never leaves the key out of the signed value, and is kept in the
        /// configuration file.
        /// </summary>
        [Test]
        public async Task OverOCPP21_TheMetersKey_IsFiscalMeteringsPublicKey_AndGoesAsOCPPCommCtrlrSays()
        {

            var signer = new SigningMeter();

            await using var meter = await MeterOnTheBench.Serving(pki, signer);

            await SignedBy(meter);

            await using var csms  = await Registered("2.1");

            var keyBefore   = await VariableOf(csms, "v1", "FiscalMetering", 1,    "PublicKey");
            var withBefore  = await VariableOf(csms, "v2", "OCPPCommCtrlr",  null, "PublicKeyWithSignedMeterValue");
            var noSuchEVSE  = await VariableOf(csms, "v3", "FiscalMetering", 7,    "PublicKey");

            Assert.Multiple(() => {
                Assert.That(keyBefore,          Is.EqualTo(("Accepted", "")),                    "a key before the meter signed anything");
                Assert.That(withBefore,         Is.EqualTo(("Accepted", "OncePerTransaction")));
                Assert.That(noSuchEVSE.Status,  Is.Not.EqualTo("Accepted"),                      "a meter at an EVSE the station does not have");
            });

            async Task<JObject?> ASignedSession(Int32 Ends)
            {

                Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out var error), Is.True, error);
                await Until(() => Latest()?.State == SignedSessionState.Running, "the meter was not told the session began: " + Latest()?.ToJSON());
                Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out error), Is.True, error);
                await Until(() => Latest()?.State == SignedSessionState.Signed, "the session was not signed: " + Latest()?.ToJSON());

                JObject[] Ended()
                    => [.. csms.Requests("TransactionEvent").Select(request => (JObject) request[3]!).Where(request => request.Value<String>("eventType") == "Ended")];

                await Until(() => Ended().Length >= Ends, "the CSMS was not told the transaction ended");

                return Ended()[Ends - 1]["meterValue"]?[0]?["sampledValue"]?[0]?["signedMeterValue"] as JObject;

            }

            var first = await ASignedSession(1);

            Assert.That(Encoding.UTF8.GetString(Convert.FromBase64String(first?.Value<String>("publicKey") ?? "")),
                        Is.EqualTo("oca:base16:asn1:" + SigningMeter.PublicKey).IgnoreCase);

            var keyAfter = await VariableOf(csms, "v4", "FiscalMetering", 1, "PublicKey");

            Assert.That(keyAfter.Value, Is.EqualTo(OCAKey(SigningMeter.PublicKey)).IgnoreCase);

            // Read only; and only what the paper names.
            var meterKey   = await SetVariableOf(csms, "s1", "FiscalMetering", 1,    "PublicKey",                      "x");
            var sometimes  = await SetVariableOf(csms, "s2", "OCPPCommCtrlr",  null, "PublicKeyWithSignedMeterValue",  "Sometimes");
            var never      = await SetVariableOf(csms, "s3", "OCPPCommCtrlr",  null, "PublicKeyWithSignedMeterValue",  "Never");

            Assert.Multiple(() => {
                Assert.That(meterKey,                                                    Is.EqualTo("Rejected"));
                Assert.That(sometimes,                                                   Is.EqualTo("Rejected"));
                Assert.That(never,                                                       Is.EqualTo("Accepted"));
                Assert.That(Station.MeterPublicKeyWith,                                  Is.EqualTo("Never"));
                Assert.That(MeterValuesInTheFile()?.Value<String>("publicKey"),         Is.EqualTo("Never"), "not kept in the configuration file");
            });

            var withAfter = await VariableOf(csms, "v5", "OCPPCommCtrlr", null, "PublicKeyWithSignedMeterValue");

            Assert.That(withAfter.Value, Is.EqualTo("Never"));

            var second = await ASignedSession(2);

            Assert.That(second?["publicKey"], Is.Null, "a key with Never");

        }

        #endregion

    }

}
