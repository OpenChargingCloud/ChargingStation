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

using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.OCPP.Node;

using OCPPC = cloud.charging.open.protocols.OCPP;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The roots of the meters the station reads over Modbus/TLS, as a CSMS
    /// deletes them as EnergyMeterRootCertificate (white paper "Secure Modbus",
    /// section 9.2): not the one a meter is believed through, and a meter whose
    /// root was taken away all the same is connected anew.
    /// </summary>
    public partial class MeterTests
    {

        #region TheRootAMeterIsReadThrough_IsKept_AndOneTakenAwayConnectsTheMeterAnew()

        /// <summary>
        /// A CSMS does not delete the root the meter of EVSE 1 is believed
        /// through: the answer names the EVSE. Taken away on the certificate
        /// page, the meter is connected anew, and its certificate is refused at
        /// that handshake - it was not read on the strength of a root that is
        /// gone.
        /// </summary>
        [Test]
        public async Task TheRootAMeterIsReadThrough_IsKept_AndOneTakenAwayConnectsTheMeterAnew()
        {

            ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            await Until(() => StateOf(1) == "reading", "the meter was not read: " + MeterOfEVSE(1));

            using var root = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(pki!, "ca.crt"));

            var refused = await Station.OCPPv2_1Node.CertificateSources.DeleteAsync(OCPPC.CertificateHashes.Of(root), "CSMS");
            var entry   = Station.Certificates.ByKind(CertificateKind.TLSRoot).Single(candidate => candidate.Thumbprint == CertificateEntry.ThumbprintOf(root));

            Assert.Multiple(() => {
                Assert.That(refused.Status,          Is.EqualTo(OCPPC.CertificateAnswerStatus.Failed));
                Assert.That(refused.ReasonCode,      Is.EqualTo(MeterRootCertificates.EnergyMeterUntrusted));
                Assert.That(refused.AdditionalInfo,  Does.Contain($"EVSE 1 (127.0.0.1:{meterA.Port})"));
            });

            Assert.That(Station.Certificates.Remove(entry.Id, CertificateKind.TLSRoot, out var error, out _), Is.True, error);

            await Until(() => MeterVariable(1, "CertificateStatus") is String status && status.Length > 0 && status != "Accepted",
                        () => $"the meter was not connected anew: {MeterVariable(1, "CertificateStatus")}, {MeterOfEVSE(1)}");

            Assert.That(StateOf(1), Is.Not.EqualTo("reading"));

        }

        #endregion

    }

}
