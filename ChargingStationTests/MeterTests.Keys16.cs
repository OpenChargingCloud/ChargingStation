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

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.OCPP.Node;

using OCPPv1_6  = cloud.charging.open.protocols.OCPPv1_6;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The meters as a central system of OCPP 1.6 reads and changes them: the
    /// configuration keys "meters.identities" and "meters.&lt;n&gt;.*" that
    /// stand for ModbusTLSClientController (white paper "Secure Modbus",
    /// section 9.6).
    /// </summary>
    public partial class MeterTests
    {

        #region (helpers) Keys16 / Key16(Key) / ChangeKey16(Key, Value)

        private OCPPv1_6.CP.IConfigurationKeySource Keys16
            => Station.OCPPv1_6Node.ConfigurationKeySources.OfType<ModbusTLSClientKeys16>().Single();

        private String? Key16(String Key)
            => Keys16.Get(Key)?.Value;

        private Task<OCPPv1_6.ConfigurationStatus?> ChangeKey16(String Key, String Value)
            => Keys16.ChangeAsync(Key, Value, "CP-16");

        #endregion


        #region ACentralSystemBeginsReadingAMeter_AndPinsIt()

        /// <summary>
        /// "meters.1.url" begins reading the meter of EVSE 1, which goes into
        /// the file and is read; its keys then say as whom it is read and what
        /// it showed, and "meters.1.certificatePins" holds it to that
        /// certificate - as SetVariables of OCPP 2.1 would.
        /// </summary>
        [Test]
        public async Task ACentralSystemBeginsReadingAMeter_AndPinsIt()
        {

            var identity = ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            Assert.Multiple(() => {
                Assert.That(Keys16.Keys,                Does.Contain("meters.identities"));
                Assert.That(Keys16.Keys,                Does.Contain("meters.1.url").And.Contain("meters.2.url"));
                Assert.That(Keys16.Keys,                Does.Contain("meters.1.rootCAs").And.Contain("meters.1.totpSecret").And.Contain("meters.1.sshHostKeyPins"));
                Assert.That(Key16("meters.identities"), Is.EqualTo($"{identity}={SunSpecRoles.ReadOnly}"));
                Assert.That(Key16("meters.1.url"),      Is.Empty);
                Assert.That(Key16("meters.1.state"),    Is.EqualTo("notRead"));
                Assert.That(EntryInTheFile(1),          Is.Null);
            });

            Assert.That(await ChangeKey16("meters.1.url", $"mbaps://127.0.0.1:{meterA.Port}"), Is.EqualTo(OCPPv1_6.ConfigurationStatus.Accepted));

            Assert.That(EntryInTheFile(1), Is.Not.Null, "the meter was not written down");

            await Until(() => StateOf(1) == "reading", "the meter begun over OCPP 1.6 was not read: " + MeterOfEVSE(1));

            Assert.Multiple(() => {
                Assert.That(Key16("meters.1.url"),                     Is.EqualTo($"mbaps://127.0.0.1:{meterA.Port}"));
                Assert.That(Key16("meters.1.state"),                   Is.EqualTo("reading"));
                Assert.That(Key16("meters.1.readRole"),                Is.EqualTo(SunSpecRoles.ReadOnly));
                Assert.That(Key16("meters.1.writeRole"),               Is.Empty);
                Assert.That(Key16("meters.1.certificateStatus"),       Is.EqualTo("Accepted"));
                Assert.That(Key16("meters.1.certificateFingerprint"),  Is.EqualTo(MetersCertificate()).IgnoreCase);
            });

            Assert.That(await ChangeKey16("meters.1.certificatePins", Key16("meters.1.certificateFingerprint")!), Is.EqualTo(OCPPv1_6.ConfigurationStatus.Accepted));

            Assert.Multiple(() => {
                Assert.That(EntryInTheFile(1)!.Value<String>("certificateFingerprint"),  Is.EqualTo(MetersCertificate()).IgnoreCase);
                Assert.That(Key16("meters.1.certificatePins"),                           Is.EqualTo(MetersCertificate()).IgnoreCase);
            });

            await Until(() => StateOf(1) == "reading", "the meter held to the certificate it shows was not read: " + MeterOfEVSE(1));

        }

        #endregion

        #region WhatOCPP21WouldRefuseIsRejected_AndNothingIsWritten()

        /// <summary>
        /// A key whose change SetVariables would refuse is Rejected, and the
        /// file stays as it was: what a mismatch comes to for a meter held to
        /// nothing, a value out of the variable's limits, a key that is read
        /// only. A password is written and never read. A key of an EVSE the
        /// station does not have, or of no variable, is none of the meters'.
        /// </summary>
        [Test]
        public async Task WhatOCPP21WouldRefuseIsRejected_AndNothingIsWritten()
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            var before = EntryInTheFile(1)!.ToString();

            var mismatch  = await ChangeKey16("meters.1.onPinMismatch",  "Record");
            var unit      = await ChangeKey16("meters.1.unit",           "256");
            var noPin     = await ChangeKey16("meters.1.rootPins",       "no-pin");
            var state     = await ChangeKey16("meters.1.state",          "reading");
            var listed    = await ChangeKey16("meters.identities",       "a=ReadOnly");
            var noEVSE    = await ChangeKey16("meters.9.url",            $"mbaps://127.0.0.1:{meterA.Port}");
            var colour    = await ChangeKey16("meters.1.colour",         "blue");

            Assert.Multiple(() => {

                Assert.That(mismatch,                        Is.EqualTo(OCPPv1_6.ConfigurationStatus.Rejected));
                Assert.That(unit,                            Is.EqualTo(OCPPv1_6.ConfigurationStatus.Rejected));
                Assert.That(noPin,                           Is.EqualTo(OCPPv1_6.ConfigurationStatus.Rejected));
                Assert.That(state,                           Is.EqualTo(OCPPv1_6.ConfigurationStatus.Rejected));
                Assert.That(listed,                          Is.EqualTo(OCPPv1_6.ConfigurationStatus.Rejected));
                Assert.That(EntryInTheFile(1)!.ToString(),   Is.EqualTo(before));

                Assert.That(Keys16.Get("meters.1.password")?.AccessRights,  Is.EqualTo(OCPPv1_6.AccessRights.WriteOnly));
                Assert.That(Key16     ("meters.1.password"),                Is.Empty);
                Assert.That(Keys16.Get("meters.1.state")?.AccessRights,     Is.EqualTo(OCPPv1_6.AccessRights.ReadOnly));
                Assert.That(Keys16.Get("METERS.1.ROOTCAS")?.Key,            Is.EqualTo("meters.1.rootCAs"));

                Assert.That(noEVSE,                    Is.Null);
                Assert.That(colour,                    Is.Null);
                Assert.That(Keys16.Get("meters.9.url"), Is.Null);

            });

        }

        #endregion

    }

}
