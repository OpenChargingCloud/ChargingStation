/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of Open Charging Cloud ChargingStation <https://github.com/OpenChargingCloud/ChargingStation>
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

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

using cloud.charging.open.protocols.OCPP;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.SecureShell;

using CSMS = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// EnrollCertificate of a LogUploadClientCertificate or a
    /// FirmwareDownloadClientCertificate (white paper "Certificate Enrollment
    /// over OCPP", section 6.3): the station makes the key, asks for its
    /// certificate in SignCertificate under the request id, and once
    /// CertificateSigned brings it, shows it to the https file servers of the
    /// direction that ask for one - to the hosts of the extension "file-server"
    /// only, where it names some -, the one it replaced kept until a transfer
    /// has worked with the new one.
    /// </summary>
    public partial class MeterTests
    {

        private static JObject EnrollForFileTransfers(Int32 RequestId, String CertificateType, params String[]? Hosts)
        {

            var enroll = new JObject(new JProperty("requestId",        RequestId),
                                     new JProperty("certificateType",  CertificateType));

            if (Hosts is not null)
                enroll.Add("extensions", new JArray(new JObject(new JProperty("@context",  CertificateEnrollment.FileServer),
                                                                new JProperty("critical",  true),
                                                                new JProperty("hosts",     new JArray(Hosts)))));

            return enroll;

        }

        private async Task<String> SignedFor(CSMS CSMS, Int32 RequestId, String CertificateType)
        {

            await Until(() => CSMS.Requests("SignCertificate").Any(request => request[3]?["requestId"]?.Value<Int32>() == RequestId),
                        $"the station did not ask for the certificate of EnrollCertificate {RequestId} in SignCertificate");

            var asked  = (JObject) CSMS.Requests("SignCertificate").Last(request => request[3]?["requestId"]?.Value<Int32>() == RequestId)[3];

            Assert.That(asked["certificateType"]?.Value<String>(), Is.EqualTo(CertificateType));

            var signed = await Asked(CSMS, "CertificateSigned", new JObject(
                                                                    new JProperty("certificateChain",  IssuedForTheMeters(asked["csr"]!.Value<String>()!)),
                                                                    new JProperty("certificateType",   CertificateType),
                                                                    new JProperty("requestId",         RequestId)
                                                                ));

            Assert.That(signed["status"]?.Value<String>(), Is.EqualTo("Accepted"), signed.ToString(Formatting.None));

            return asked["csr"]!.Value<String>()!;

        }

        #region AFileServersClientCertificateIsEnrolled_AndShownForItsDirection(Version)

        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AFileServersClientCertificateIsEnrolled_AndShownForItsDirection(String Version)
        {

            await using var csms = await Registered(Version);

            var first  = await Asked(csms, "EnrollCertificate", EnrollForFileTransfers(61, CertificateEnrollment.LogUploadClientCertificate, "logs.example.org"));

            Assert.That(first["status"]?.Value<String>(), Is.EqualTo("Accepted"), first.ToString(Formatting.None));

            Assert.That(Station.FileTransferClientCertificateOf(FileTransferDirections.Upload), Is.Null, "a certificate is shown before it came");

            await SignedFor(csms, 61, CertificateEnrollment.LogUploadClientCertificate);

            await Until(() => Station.FileTransferClientCertificateOf(FileTransferDirections.Upload) is not null,
                        "the uploads do not show the enrolled certificate");

            var shown  = Station.FileTransferClientCertificateOf(FileTransferDirections.Upload)!;

            Assert.Multiple(() => {
                Assert.That(Station.Certificates.ByKind(CertificateKind.TLSIdentity).Select(entry => entry.Id),  Does.Contain(shown.Identity));
                Assert.That(shown.Hosts,                                                                         Is.EqualTo(new[] { "logs.example.org" }));
                Assert.That(shown.Previous,                                                                      Is.Null);
                Assert.That(Station.FileTransferClientCertificateOf(FileTransferDirections.Download),            Is.Null, "the downloads show the certificate of the uploads");
                Assert.That(Station.OCPPConnecting.Enrollments.All,                                              Is.Empty);
            });

            // Another one: shown to every server that asks, the first kept as the one before.
            var second = await Asked(csms, "EnrollCertificate", EnrollForFileTransfers(62, CertificateEnrollment.LogUploadClientCertificate, null));

            Assert.That(second["status"]?.Value<String>(), Is.EqualTo("Accepted"), second.ToString(Formatting.None));

            await SignedFor(csms, 62, CertificateEnrollment.LogUploadClientCertificate);

            await Until(() => Station.FileTransferClientCertificateOf(FileTransferDirections.Upload)?.Identity != shown.Identity,
                        "the uploads do not show the second certificate");

            var next   = Station.FileTransferClientCertificateOf(FileTransferDirections.Upload)!;

            Assert.Multiple(() => {
                Assert.That(next.Hosts,     Is.Empty);
                Assert.That(next.Previous,  Is.EqualTo(shown.Identity));
            });

            // Downloads, for themselves.
            var firmware = await Asked(csms, "EnrollCertificate", EnrollForFileTransfers(63, CertificateEnrollment.FirmwareDownloadClientCertificate, null));

            Assert.That(firmware["status"]?.Value<String>(), Is.EqualTo("Accepted"), firmware.ToString(Formatting.None));

            await SignedFor(csms, 63, CertificateEnrollment.FirmwareDownloadClientCertificate);

            await Until(() => Station.FileTransferClientCertificateOf(FileTransferDirections.Download) is not null,
                        "the downloads do not show the enrolled certificate");

            Assert.That(Station.FileTransferClientCertificateOf(FileTransferDirections.Upload)?.Identity, Is.EqualTo(next.Identity));

        }

        #endregion

        #region HostsThatAreNoHosts_AreRefused()

        [Test]
        public async Task HostsThatAreNoHosts_AreRefused()
        {

            await using var csms = await Registered("2.1");

            var answer = await Asked(csms, "EnrollCertificate", EnrollForFileTransfers(64, CertificateEnrollment.LogUploadClientCertificate, "two words"));

            Assert.Multiple(() => {
                Assert.That(answer["status"]?.Value<String>(),  Is.EqualTo("Rejected"), answer.ToString(Formatting.None));
                Assert.That(ReasonOf(answer),                   Is.EqualTo(CertificateEnrollment.InvalidExtension));
                Assert.That(csms.Requests("SignCertificate"),   Is.Empty);
            });

        }

        #endregion

    }

}
