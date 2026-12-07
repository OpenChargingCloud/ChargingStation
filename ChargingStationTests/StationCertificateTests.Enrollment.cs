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

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

using cloud.charging.open.protocols.OCPP;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// EnrollCertificate of the station's own ChargingStationCertificate (white
    /// paper "Certificate Enrollment over OCPP", section 6.2): a renewal the CSMS
    /// asks for with what it adds to the station's name, answered as use case A02
    /// is - SignCertificate, now under the request id of the EnrollCertificate,
    /// and CertificateSigned, after which the connection shows the new
    /// certificate from its next connect on.
    /// </summary>
    public partial class StationCertificateTests
    {

        private static JObject EnrollOwn(Int32 RequestId, params JProperty[] More)
        {

            var enroll = new JObject(new JProperty("requestId",        RequestId),
                                     new JProperty("certificateType",  CertificateEnrollment.ChargingStationCertificate));

            foreach (var property in More)
                enroll.Add(property);

            return enroll;

        }

        private static String ReasonOf(JObject Answer)
            => Answer["statusInfo"]?["reasonCode"]?.Value<String>() ?? "";


        #region EnrollCertificate_MakesAKeyWithWhatTheCSMSAdds_AndCertificateSignedConnectsWithIt()

        /// <summary>
        /// The CSMS adds an organizational unit to the station's name: the key
        /// is made, its signing request goes out under the request id, the name
        /// it asks for is the station's with the unit, and the certificate
        /// CertificateSigned brings under that request id is shown from the next
        /// connect on - while the connection that is up stays up.
        /// </summary>
        [Test]
        public async Task EnrollCertificate_MakesAKeyWithWhatTheCSMSAdds_AndCertificateSignedConnectsWithIt()
        {

            var (connection, keyId, _) = await Connected();

            var enrolled = await csms!.Ask("EnrollCertificate", EnrollOwn(51, new JProperty("subject", new JObject(new JProperty("organizationalUnitName", "Chargers")))));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            await Until(() => csms.Requests("SignCertificate").Length == 1 && station!.KeysWaitingForTheirCertificate.Count == 1,
                        "Asking for the certificate in SignCertificate");

            var asked    = (JObject) csms.Requests("SignCertificate")[0][3];
            var csr      = asked["csr"]!.Value<String>()!;
            var subject  = CertificateRequest.LoadSigningRequestPem(csr, HashAlgorithmName.SHA256).SubjectName.Name;

            Assert.Multiple(() => {
                Assert.That(asked["requestId"]?.Value<Int32>(),          Is.EqualTo(51));
                Assert.That(asked["certificateType"]?.Value<String>(),   Is.EqualTo("ChargingStationCertificate"));
                Assert.That(enrolled["identityId"]?.Value<String>(),     Is.EqualTo(station!.KeysWaitingForTheirCertificate.Single()));
                Assert.That(subject,                                     Does.Contain("CN=cs001").And.Contain("OU=Chargers"));
                Assert.That(Entry.CertificateId,                         Is.EqualTo(keyId),  "the connection was switched before there was a certificate to switch to");
                Assert.That(IsConnected(connection),                     Is.True,            "asking for a certificate cost the connection");
            });

            var next     = Issued(csr);
            var signed   = Signed(next);

            signed.Add("requestId", 51);

            var answer   = await csms.Ask("CertificateSigned", signed);

            Assert.That(answer["status"]?.Value<String>(), Is.EqualTo("Accepted"), answer.ToString(Formatting.None));

            await ShownOnceItDropped(connection, next);

            Assert.Multiple(() => {
                Assert.That(station.KeysWaitingForTheirCertificate,     Is.Empty);
                Assert.That(WaitingKeys,                                Is.Empty);
                Assert.That(station.OCPPConnecting.Enrollments.All,     Is.Empty,  "the enrollment still waits once its certificate came");
            });

        }

        #endregion

        #region EnrollCertificate_OfWhatTheStationDoesNotShowOrMayNotBeCalled_IsRefused()

        /// <summary>
        /// A renewal of a certificate no connection shows is refused with
        /// UnknownCertificate; a name the station goes by, set by the CSMS, with
        /// SubjectNotAllowed; and a signing request the CSMS does not take lets
        /// go of the key made for it.
        /// </summary>
        [Test]
        public async Task EnrollCertificate_OfWhatTheStationDoesNotShowOrMayNotBeCalled_IsRefused()
        {

            await Connected();

            var unknown  = await csms!.Ask("EnrollCertificate", EnrollOwn(61, new JProperty("replaces", new JObject(
                                                                                                    new JProperty("hashAlgorithm",   "SHA256"),
                                                                                                    new JProperty("issuerNameHash",  new String('a', 64)),
                                                                                                    new JProperty("issuerKeyHash",   new String('b', 64)),
                                                                                                    new JProperty("serialNumber",    "0badc0de")
                                                                                                ))));

            var named    = await csms.Ask("EnrollCertificate", EnrollOwn(62, new JProperty("subject", new JObject(new JProperty("commonName", "somebody-else")))));

            Assert.Multiple(() => {
                Assert.That(ReasonOf(unknown),  Is.EqualTo(CertificateEnrollment.UnknownCertificate),  unknown.ToString(Formatting.None));
                Assert.That(ReasonOf(named),    Is.EqualTo(CertificateEnrollment.SubjectNotAllowed),   named.  ToString(Formatting.None));
                Assert.That(WaitingKeys,        Is.Empty,  "a key was made for what was refused");
            });

            csms.SignCertificateStatus = "Rejected";

            var enrolled = await csms.Ask("EnrollCertificate", EnrollOwn(63));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            await Until(() => csms.Requests("SignCertificate").Length == 1 && !WaitingKeys.Any() && station!.OCPPConnecting.Enrollments.All.Count == 0,
                        "Letting go of the key whose signing request was rejected",
                        () => $"waiting: {String.Join(", ", WaitingKeys)}; enrollments: {station!.OCPPConnecting.Enrollments.All.Count}");

        }

        #endregion

    }

}
