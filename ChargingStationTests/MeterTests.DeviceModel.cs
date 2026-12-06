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

using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;

using OCPPv2_1  = cloud.charging.open.protocols.OCPPv2_1;
using URL       = org.GraphDefined.Vanaheimr.Hermod.HTTP.URL;
using I18NString = org.GraphDefined.Vanaheimr.Illias.I18NString;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// What a meter's certificate is held to, and how it was judged at its
    /// last handshake, in the OCPP 2.1 Device Model: the variables of its
    /// ModbusTLSClientController as a name server's DNSServerController has
    /// them (white paper "Secure Modbus", section 9.1).
    /// </summary>
    public partial class MeterTests
    {

        #region (helpers) MeterVariable(EVSE, Variable) / SetMeterVariables(EVSE, Entries) / SecurityEventsTold()

        /// <summary>
        /// A variable of the meter of an EVSE, as a CSMS reads it.
        /// </summary>
        private String? MeterVariable(Byte    EVSE,
                                      String  Variable)
        {

            var node = Station.OCPPv2_1Node;

            return OCPPv2_1.DeviceModel.GetVariables([ new OCPPv2_1.GetVariableData(new OCPPv2_1.Component(nameof(OCPPv2_1.ModbusTLSClientController), EVSE.ToString()),
                                                                                    new OCPPv2_1.Variable(Variable)) ],
                                                     (name, evse) => node.GetComponentConfigs(name, evse)).Single().AttributeValue;

        }

        /// <summary>
        /// Variables of the meter of an EVSE, as a CSMS sets them in one request.
        /// </summary>
        private async Task<OCPPv2_1.SetVariableResult[]> SetMeterVariables(Byte                                       EVSE,
                                                                           params (String Variable, String Value)[]   Entries)
        {

            var node    = Station.OCPPv2_1Node;

            var request = new OCPPv2_1.CSMS.SetVariablesRequest(
                              Destination:   SourceRouting.To(node.Id),
                              VariableData:  [.. Entries.Select(entry => new OCPPv2_1.SetVariableData(
                                                                             Component:       new OCPPv2_1.Component(nameof(OCPPv2_1.ModbusTLSClientController), EVSE.ToString()),
                                                                             Variable:        new OCPPv2_1.Variable(entry.Variable),
                                                                             AttributeValue:  entry.Value
                                                                         ))]
                          );

            return [.. await OCPPv2_1.DeviceModel.SetVariablesAsync(request, (name, evse) => node.GetComponentConfigs(name, evse), default, node.NewInstanceOf)];

        }

        /// <summary>
        /// The security events waiting for the CSMS of OCPP 2.1, with their techInfo.
        /// </summary>
        private (String Type, String? TechInfo)[] SecurityEventsTold()

            => [.. Station.OCPPv2_1Node.OfflineQueue.Pending.Where (message => message.Kind == "SecurityEventNotification").
                                                             Select(message => (message.Payload.Value<String>("type")!, message.Payload.Value<String>("techInfo")))];

        private static String Said(IEnumerable<OCPPv2_1.SetVariableResult> Results)

            => String.Join(" | ", Results.Select(result => $"{result.Variable.Name}: {result.AttributeStatus} {result.AttributeStatusInfo?.AdditionalInfo}"));

        #endregion


        #region AMetersCertificateIsShownAsItWasJudged()

        /// <summary>
        /// A meter read over Modbus/TLS says in the Device Model how its
        /// certificate was judged at the last handshake - what a CSMS reads to
        /// pin it - and that it is held to nothing.
        /// </summary>
        [Test]
        public async Task AMetersCertificateIsShownAsItWasJudged()
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            Assert.That(MeterVariable(1, "CertificateStatus"),  Is.Empty, "a meter read nowhere was judged");

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            await Until(() => StateOf(1) == "reading", "the meter was not read: " + MeterOfEVSE(1));

            Assert.Multiple(() => {
                Assert.That(MeterVariable(1, "CertificateStatus"),       Is.EqualTo("Accepted"));
                Assert.That(MeterVariable(1, "Problem"),                 Is.EqualTo("false"));
                Assert.That(MeterVariable(1, "CertificateFingerprint"),  Is.EqualTo(MetersCertificate()).IgnoreCase);
                Assert.That(MeterVariable(1, "RootFingerprint"),         Is.Not.Empty);
                Assert.That(MeterVariable(1, "KnownSince"),              Does.Match(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$"));
                Assert.That(MeterVariable(1, "CertificatePins"),         Is.Empty);
                Assert.That(MeterVariable(1, "RootPins"),                Is.Empty);
                Assert.That(MeterVariable(1, "RootCAs"),                 Is.Empty);
                Assert.That(MeterVariable(1, "OnPinMismatch"),           Is.EqualTo("Refuse"));
                Assert.That(MeterVariable(1, "TrustOnFirstUse"),         Is.EqualTo("None"));
            });

        }

        #endregion

        #region ACSMSPinsAMeter_AndIsNotToldOfItsOwnChange()

        /// <summary>
        /// A CSMS pins the certificate the meter showed, which goes into the
        /// meter's entry of the file, and is not told back of its own change;
        /// pinned to another one, the meter is refused, and its
        /// ModbusTLSClientController says so.
        /// </summary>
        [Test]
        public async Task ACSMSPinsAMeter_AndIsNotToldOfItsOwnChange()
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);
            await Until(() => StateOf(1) == "reading", "the meter was not read: " + MeterOfEVSE(1));

            var told    = SecurityEventsTold().Length;
            var shown   = MeterVariable(1, "CertificateFingerprint")!;
            var pinned  = await SetMeterVariables(1, ("CertificatePins", shown), ("OnPinMismatch", "Refuse"));

            Assert.Multiple(() => {
                Assert.That(pinned.Select(result => result.AttributeStatus),           Is.All.EqualTo(OCPPv2_1.SetVariableStatus.Accepted), Said(pinned));
                Assert.That(EntryInTheFile(1)!.Value<String>("certificateFingerprint"), Is.EqualTo(MetersCertificate()).IgnoreCase);
                Assert.That(MeterVariable(1, "CertificatePins"),                        Is.EqualTo(MetersCertificate()).IgnoreCase);
                Assert.That(SecurityEventsTold().Skip(told).Select(one => one.Type),    Has.None.EqualTo("ReconfigurationOfSecurityParameters"));
            });

            await Until(() => StateOf(1) == "reading", "the meter held to the certificate it shows was not read: " + MeterOfEVSE(1));

            var another = await SetMeterVariables(1, ("CertificatePins", new String('a', 64)));

            Assert.That(another.Single().AttributeStatus, Is.EqualTo(OCPPv2_1.SetVariableStatus.Accepted), Said(another));

            await Until(() => MeterVariable(1, "CertificateStatus") == "PinMismatch", () => "the meter held to another certificate was not refused: " + MeterOfEVSE(1));

            Assert.That(MeterVariable(1, "Problem"), Is.EqualTo("true"));

            // Refused, and tried again: between the two it is connecting.
            await Until(() => StateOf(1) == "untrusted", () => "the meter refused for its pin is not said to be untrusted: " + MeterOfEVSE(1));

        }

        #endregion

        #region WhatTheFileWouldRefuseIsRefused_AndNothingIsWritten()

        /// <summary>
        /// What a mismatch comes to is refused for a meter held to nothing, as
        /// the file refuses it; so is what is no fingerprint. Nothing of the
        /// request is written.
        /// </summary>
        [Test]
        public async Task WhatTheFileWouldRefuseIsRefused_AndNothingIsWritten()
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            var before      = EntryInTheFile(1)!.ToString();
            var mismatch    = await SetMeterVariables(1, ("OnPinMismatch",   "Record"));
            var noPin       = await SetMeterVariables(1, ("RootPins",        "not-a-fingerprint"));
            var noGroup     = await SetMeterVariables(1, ("RootCAs",         "two words"), ("Unit", "7"));

            Assert.Multiple(() => {
                Assert.That(mismatch.Single().AttributeStatus,              Is.EqualTo(OCPPv2_1.SetVariableStatus.Rejected), Said(mismatch));
                Assert.That(mismatch.Single().AttributeStatusInfo?.AdditionalInfo,  Does.Contain("onMismatch"));
                Assert.That(noPin.Single().AttributeStatus,                 Is.EqualTo(OCPPv2_1.SetVariableStatus.Rejected), Said(noPin));
                Assert.That(noGroup.Select(result => result.AttributeStatus),  Is.All.EqualTo(OCPPv2_1.SetVariableStatus.Rejected), Said(noGroup));
                Assert.That(EntryInTheFile(1)!.ToString(),                  Is.EqualTo(before));
            });

        }

        #endregion

        #region APinChangedOnThePageIsToldToTheCSMS_NamingTheEVSE()

        /// <summary>
        /// A change of what a meter's certificate is held to that the CSMS did
        /// not make is ReconfigurationOfSecurityParameters, naming the EVSE,
        /// the meter, what it is held to and who changed it.
        /// </summary>
        [Test]
        public async Task APinChangedOnThePageIsToldToTheCSMS_NamingTheEVSE()
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            var told = SecurityEventsTold().Length;

            var (success, error, _) = await Station.UpdateMeterConfiguration(new JObject(
                                                                                 new JProperty("evse",                    1),
                                                                                 new JProperty("host",                    "127.0.0.1"),
                                                                                 new JProperty("port",                    meterA.Port.ToUInt16()),
                                                                                 new JProperty("certificateFingerprint",  MetersCertificate())
                                                                             ),
                                                                             default,
                                                                             ChangeOrigin.Web("root"));

            Assert.That(success, Is.True, error);

            var news = SecurityEventsTold().Skip(told).ToArray();

            Assert.Multiple(() => {
                Assert.That(news.Select(one => one.Type),  Is.EqualTo(new[] { "ReconfigurationOfSecurityParameters" }));
                Assert.That(news.Single().TechInfo,        Does.StartWith($"EVSE 1 (127.0.0.1:{meterA.Port}): held to ").
                                                           And.Contain(MetersCertificate()).IgnoreCase.
                                                           And.EndWith("(by web:root)"));
            });

        }

        #endregion

        #region AMeterReadOverWSS_IsHeldToWhatItsConnectionSays()

        /// <summary>
        /// The pins of a meter read over wss:// are those of the connection it
        /// is read over: what a CSMS writes is written there, and not into the
        /// meter's entry, and read back from there.
        /// </summary>
        [Test]
        public async Task AMeterReadOverWSS_IsHeldToWhatItsConnectionSays()
        {

            Assert.That(Station.Connections.TryAddConnection(I18NString.Create("The meter of EVSE 1"),
                                                             URL.Parse("wss://meter.example.org:8443/modbus"),
                                                             "EnergyMeter",
                                                             false,
                                                             null,
                                                             null,
                                                             out var id,
                                                             out var error),
                        Is.True, error);

            var (success, saidWhy, _) = await Station.UpdateMeterConfiguration(new JObject(
                                                                                   new JProperty("evse",  1),
                                                                                   new JProperty("url",   "wss://meter.example.org:8443/modbus"),
                                                                                   new JProperty("unit",  1)
                                                                               ));

            Assert.That(success, Is.True, saidWhy);

            var told    = SecurityEventsTold().Length;
            var pin     = new String('b', 64);
            var results = await SetMeterVariables(1, ("RootPins", pin), ("TrustOnFirstUse", "Certificate"), ("RootCAs", "vendor-a"));

            Assert.Multiple(() => {
                Assert.That(results.Select(result => result.AttributeStatus),  Is.All.EqualTo(OCPPv2_1.SetVariableStatus.Accepted), Said(results));
                Assert.That(SecurityEventsTold().Skip(told).Select(one => one.Type),
                                                                                Has.None.EqualTo("ReconfigurationOfSecurityParameters"), "the CSMS was told of its own change");
                Assert.That(Station.Connections.CopyOf(id!)!.Pins?.Roots,       Is.EqualTo(new[] { pin }));
                Assert.That(Station.Connections.CopyOf(id!)!.Pins?.RootGroup,   Is.EqualTo("vendor-a"));
                Assert.That(EntryInTheFile(1)!["rootFingerprint"],              Is.Null);
                Assert.That(MeterVariable(1, "RootPins"),                       Is.EqualTo(pin));
                Assert.That(MeterVariable(1, "TrustOnFirstUse"),                Is.EqualTo("Certificate"));
                Assert.That(MeterVariable(1, "RootCAs"),                        Is.EqualTo("vendor-a"));
            });

        }

        #endregion

        #region AMeterReadOverWS_HasNoCertificateToHoldItTo()

        /// <summary>
        /// A meter read over ws:// shows no certificate of its own: its pins are
        /// refused, and read empty.
        /// </summary>
        [Test]
        public async Task AMeterReadOverWS_HasNoCertificateToHoldItTo()
        {

            Assert.That(Station.Connections.TryAddConnection(I18NString.Create("The meter of EVSE 1"),
                                                             URL.Parse("ws://meter.example.org:8080/modbus"),
                                                             "EnergyMeter",
                                                             false,
                                                             null,
                                                             null,
                                                             out _,
                                                             out var error),
                        Is.True, error);

            var (success, saidWhy, _) = await Station.UpdateMeterConfiguration(new JObject(
                                                                                   new JProperty("evse",  1),
                                                                                   new JProperty("url",   "ws://meter.example.org:8080/modbus"),
                                                                                   new JProperty("unit",  1)
                                                                               ));

            Assert.That(success, Is.True, saidWhy);

            var results = await SetMeterVariables(1, ("CertificatePins", new String('c', 64)));

            Assert.Multiple(() => {
                Assert.That(results.Single().AttributeStatus,                      Is.EqualTo(OCPPv2_1.SetVariableStatus.Rejected), Said(results));
                Assert.That(results.Single().AttributeStatusInfo?.AdditionalInfo,  Does.Contain("without TLS of its own"));
                Assert.That(MeterVariable(1, "CertificatePins"),                    Is.Empty);
                Assert.That(MeterVariable(1, "CertificateStatus"),                  Is.Empty);
            });

        }

        #endregion

    }

}
