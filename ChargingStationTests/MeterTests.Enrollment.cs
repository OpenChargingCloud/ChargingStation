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
using cloud.charging.open.protocols.WWCP.Node.Certificates;

using OCPPv2_1    = cloud.charging.open.protocols.OCPPv2_1;
using I18NString  = org.GraphDefined.Vanaheimr.Illias.I18NString;
using URL         = org.GraphDefined.Vanaheimr.Hermod.HTTP.URL;
using CSMS        = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// EnrollCertificate of a ModbusTLSClientCertificate (white paper
    /// "Certificate Enrollment over OCPP", section 6.1, and "Secure Modbus",
    /// section 9.4): the CSMS has the station make the key its meters are read
    /// with, signs what the station asks in SignCertificate under the request id
    /// of the EnrollCertificate, and the meters read with it once it comes.
    /// </summary>
    public partial class MeterTests
    {

        #region (helpers) Registered(Version), Asked(CSMS, Action, Payload), IssuedForTheMeters(CSR, Role)

        /// <summary>
        /// A CSMS of the given version of OCPP the station is registered with.
        /// </summary>
        private async Task<CSMS> Registered(String Version)
        {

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
        /// What the station answers the CSMS to a request of the given action.
        /// </summary>
        private static async Task<JObject> Asked(CSMS     CSMS,
                                                 String   Action,
                                                 JObject  Payload)
        {

            var id = Guid.NewGuid().ToString("N");

            await CSMS.Ask(new JArray(2, id, Action, Payload).ToString(Formatting.None));

            var answer = await CSMS.Sent(message => message[0].Value<Int32>() != 2 && message[1].Value<String>() == id);

            Assert.That(answer,                       Is.Not.Null,   $"{Action} was not answered.");
            Assert.That(answer![0].Value<Int32>(),    Is.EqualTo(3), $"{Action} was answered with an error: {answer.ToString(Formatting.None)}");

            return (JObject) answer[2];

        }

        /// <summary>
        /// What the CA of the bench's PKI that issues the clients makes of a
        /// signing request - with the role extension the request carries - and
        /// that CA, as a CA hands a chain back.
        /// </summary>
        private String IssuedForTheMeters(String CSR, Boolean WithItsExtensions = true)
        {

            using var issuer   = X509Certificate2.CreateFromPemFile(Path.Combine(pki, "issuing-clients-ca.crt"),
                                                                    Path.Combine(pki, "issuing-clients-ca.key"));

            var request        = CertificateRequest.LoadSigningRequestPem(CSR,
                                                                          HashAlgorithmName.SHA256,
                                                                          WithItsExtensions
                                                                              ? CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions
                                                                              : CertificateRequestLoadOptions.Default);

            using var ecdsa    = issuer.GetECDsaPrivateKey();
            using var rsa      = ecdsa is null ? issuer.GetRSAPrivateKey() : null;

            var generator      = ecdsa is not null
                                     ? X509SignatureGenerator.CreateForECDsa(ecdsa)
                                     : X509SignatureGenerator.CreateForRSA(rsa!, RSASignaturePadding.Pkcs1);

            var notAfter       = new DateTimeOffset(issuer.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            var wanted         = DateTimeOffset.UtcNow.AddDays(200);

            using var issued   = request.Create(issuer.SubjectName,
                                                generator,
                                                DateTimeOffset.UtcNow.AddMinutes(-5),
                                                wanted < notAfter ? wanted : notAfter,
                                                Guid.NewGuid().ToByteArray());

            return issued.ExportCertificatePem() + "\n" + issuer.ExportCertificatePem();

        }

        private static JObject MetersExtension(String Role, String Use, params Int32[] EVSEs)

            => new (
                   new JProperty("@context",  CertificateEnrollment.ModbusTLS),
                   new JProperty("critical",  true),
                   new JProperty("role",      Role),
                   new JProperty("evses",     new JArray(EVSEs)),
                   new JProperty("use",       Use)
               );

        private static JObject Enroll(Int32 RequestId, params JObject[] Extensions)

            => new (
                   new JProperty("requestId",        RequestId),
                   new JProperty("certificateType",  CertificateEnrollment.ModbusTLSClientCertificate),
                   new JProperty("extensions",       new JArray(Extensions))
               );

        private static String ReasonOf(JObject Answer)
            => Answer["statusInfo"]?["reasonCode"]?.Value<String>() ?? "";

        #endregion


        #region AMetersCertificateIsEnrolled_AndTheMeterIsReadWithIt(Version)

        /// <summary>
        /// The CSMS has the station make a key with the role ReadOnly for the
        /// meter of EVSE 1, which is read with nothing yet: the station asks for
        /// its certificate in SignCertificate under the request id, and the
        /// meter is read with the certificate CertificateSigned brings - over
        /// OCPP 2.1 as over OCPP 1.6.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AMetersCertificateIsEnrolled_AndTheMeterIsReadWithIt(String Version)
        {

            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            await using var csms = await Registered(Version);

            var enrolled = await Asked(csms, "EnrollCertificate", Enroll(41, MetersExtension("ReadOnly", "read", 1)));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            var keyId    = enrolled["identityId"]?.Value<String>();

            await Until(() => csms.Requests("SignCertificate").Length == 1, "the station did not ask for the certificate in SignCertificate");

            var asked    = (JObject) csms.Requests("SignCertificate")[0][3];

            Assert.Multiple(() => {
                Assert.That(keyId,                                         Is.Not.Null.And.Not.Empty);
                Assert.That(WaitingKeysOfTheStation,                       Does.Contain(keyId),  "the key does not wait among the signing requests of the store");
                Assert.That(asked["requestId"]?.Value<Int32>(),            Is.EqualTo(41));
                Assert.That(asked["certificateType"]?.Value<String>(),     Is.EqualTo(CertificateEnrollment.ModbusTLSClientCertificate));
                Assert.That(asked["csr"]?.Value<String>(),                 Does.Contain("BEGIN CERTIFICATE REQUEST"));
            });

            var chain    = IssuedForTheMeters(asked["csr"]!.Value<String>()!);

            var signed   = await Asked(csms, "CertificateSigned", new JObject(
                                                                      new JProperty("certificateChain",  chain),
                                                                      new JProperty("certificateType",   CertificateEnrollment.ModbusTLSClientCertificate),
                                                                      new JProperty("requestId",         41)
                                                                  ));

            Assert.That(signed["status"]?.Value<String>(), Is.EqualTo("Accepted"), signed.ToString(Formatting.None));

            // The meter may be read with the certificate as soon as the store
            // has it - as the identity with the least role that may read -,
            // before its entry is saved to read with it.
            await Until(() => StateOf(1) == "reading" && EntryInTheFile(1)?["identities"]?["read"]?.Type == JTokenType.String,
                        () => "the meter was not read with the enrolled certificate: " + MeterOfEVSE(1) + " " + EntryInTheFile(1));

            var identity = EntryInTheFile(1)?["identities"]?["read"]?.Value<String>();

            Assert.Multiple(() => {
                Assert.That(identity,                                                                         Is.Not.Null,  "the meter's entry does not read with the enrolled certificate");
                Assert.That(Station.Certificates.ByKind(CertificateKind.TLSIdentity).Select(entry => entry.Id),  Does.Contain(identity));
                Assert.That(WaitingKeysOfTheStation,                                                          Does.Not.Contain(keyId), "the key still waits for its certificate");
                Assert.That(Station.OCPPConnecting.Enrollments.All,                                           Is.Empty);
                Assert.That(EntryInTheFile(1)?["identities"]?["write"]?.Type ?? JTokenType.Null,              Is.EqualTo(JTokenType.Null), "the meter writes with a certificate enrolled to read");
            });

        }

        #endregion

        #region ACertificateWithoutTheRoleAskedFor_IsRejected()

        /// <summary>
        /// A certificate that does not carry the role the key was enrolled for -
        /// a CA that does not copy the role extension - is rejected with
        /// MissingExtension, and the key goes on waiting for one that does.
        /// </summary>
        [Test]
        public async Task ACertificateWithoutTheRoleAskedFor_IsRejected()
        {

            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            await using var csms = await Registered("2.1");

            var enrolled = await Asked(csms, "EnrollCertificate", Enroll(42, MetersExtension("ReadOnly", "read", 1)));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            await Until(() => csms.Requests("SignCertificate").Length == 1, "the station did not ask for the certificate in SignCertificate");

            var csr      = csms.Requests("SignCertificate")[0][3]!["csr"]!.Value<String>()!;

            var signed   = await Asked(csms, "CertificateSigned", new JObject(
                                                                      new JProperty("certificateChain",  IssuedForTheMeters(csr, WithItsExtensions: false)),
                                                                      new JProperty("certificateType",   CertificateEnrollment.ModbusTLSClientCertificate),
                                                                      new JProperty("requestId",         42)
                                                                  ));

            Assert.Multiple(() => {
                Assert.That(signed["status"]?.Value<String>(),          Is.EqualTo("Rejected"));
                Assert.That(ReasonOf(signed),                           Is.EqualTo(CertificateEnrollment.MissingExtension));
                Assert.That(WaitingKeysOfTheStation,                    Does.Contain(enrolled["identityId"]!.Value<String>()));
                Assert.That(Station.OCPPConnecting.Enrollments.All,     Has.Count.EqualTo(1));
            });

        }

        #endregion

        #region WhatTheMetersCannotTake_IsRefused()

        /// <summary>
        /// A key for the meters of an EVSE that has none, for a role no meter
        /// knows, for a use that is neither read nor write, or that is to be
        /// kept in a secure element this station has not, is not made.
        /// </summary>
        [Test]
        public async Task WhatTheMetersCannotTake_IsRefused()
        {

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);

            await using var csms = await Registered("2.1");

            var secureElement = new JObject(new JProperty("@context",       CertificateEnrollment.KeyStorage),
                                            new JProperty("secureElement",  "required"));

            var noMeter    = await Asked(csms, "EnrollCertificate", Enroll(1, MetersExtension("ReadOnly",    "read",  2)));
            var noEVSE     = await Asked(csms, "EnrollCertificate", Enroll(2, MetersExtension("ReadOnly",    "read",  7)));
            var noRole     = await Asked(csms, "EnrollCertificate", Enroll(3, MetersExtension("Superuser",   "read",  1)));
            var noUse      = await Asked(csms, "EnrollCertificate", Enroll(4, MetersExtension("ReadOnly",    "erase", 1)));
            var noElement  = await Asked(csms, "EnrollCertificate", Enroll(5, MetersExtension("ReadOnly",    "read",  1), secureElement));
            var noRoleAtAll= await Asked(csms, "EnrollCertificate", Enroll(6));

            Assert.Multiple(() => {
                Assert.That(ReasonOf(noMeter),      Is.EqualTo(CertificateEnrollment.InvalidExtension),    noMeter.  ToString(Formatting.None));
                Assert.That(ReasonOf(noEVSE),       Is.EqualTo(CertificateEnrollment.InvalidExtension),    noEVSE.   ToString(Formatting.None));
                Assert.That(ReasonOf(noRole),       Is.EqualTo(CertificateEnrollment.InvalidExtension),    noRole.   ToString(Formatting.None));
                Assert.That(ReasonOf(noUse),        Is.EqualTo(CertificateEnrollment.InvalidExtension),    noUse.    ToString(Formatting.None));
                Assert.That(ReasonOf(noElement),    Is.EqualTo(CertificateEnrollment.NoSecureKeyStorage),  noElement.ToString(Formatting.None));
                Assert.That(ReasonOf(noRoleAtAll),  Is.EqualTo(CertificateEnrollment.InvalidExtension),    noRoleAtAll.ToString(Formatting.None));
                Assert.That(WaitingKeysOfTheStation,                   Is.Empty,  "a key was made for what was refused");
                Assert.That(Station.OCPPConnecting.Enrollments.All,    Is.Empty);
            });

        }

        #endregion

        #region EightKeysWait_TheNinthIsRefused_AndOneForTheSameMetersReplacesItsKey()

        /// <summary>
        /// At most eight keys wait for their certificates: a ninth for meters and
        /// a use no key waits for is refused with TooManyPendingRequests, one for
        /// the same meters and use replaces the key that waited, which is gone
        /// from the store.
        /// </summary>
        [Test]
        public async Task EightKeysWait_TheNinthIsRefused_AndOneForTheSameMetersReplacesItsKey()
        {

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port);
            await ReadTheMeterOf(2, "127.0.0.1", meterB.Port);

            await using var csms = await Registered("2.1");

            var targets = new (String Use, Int32[] EVSEs)[] {
                              ("read",  [ 1 ]),    ("write", [ 1 ]),    ("both",  [ 1 ]),
                              ("read",  [ 2 ]),    ("write", [ 2 ]),    ("both",  [ 2 ]),
                              ("read",  [ 1, 2 ]), ("write", [ 1, 2 ]), ("both",  [ 1, 2 ])
                          };

            var keys = new List<String>();

            for (var i = 0; i < 8; i++)
            {
                var answer = await Asked(csms, "EnrollCertificate", Enroll(100 + i, MetersExtension("ReadOnly", targets[i].Use, targets[i].EVSEs)));
                Assert.That(answer["status"]?.Value<String>(), Is.EqualTo("Accepted"), $"key {i + 1}: {answer.ToString(Formatting.None)}");
                keys.Add(answer["identityId"]!.Value<String>()!);
            }

            var ninth    = await Asked(csms, "EnrollCertificate", Enroll(108, MetersExtension("ReadOnly",           targets[8].Use, targets[8].EVSEs)));
            var again    = await Asked(csms, "EnrollCertificate", Enroll(109, MetersExtension("GridServiceSunSpec", "read",         1)));

            Assert.Multiple(() => {

                Assert.That(ReasonOf(ninth),                       Is.EqualTo(CertificateEnrollment.TooManyPendingRequests), ninth.ToString(Formatting.None));
                Assert.That(again["status"]?.Value<String>(),      Is.EqualTo("Accepted"),                                  again.ToString(Formatting.None));

                Assert.That(Station.OCPPConnecting.Enrollments.All.Select(pending => pending.RequestId),
                            Is.EquivalentTo(Enumerable.Range(101, 7).Append(109)));

                Assert.That(WaitingKeysOfTheStation,               Does.Not.Contain(keys[0]),                 "the key replaced still waits in the store");
                Assert.That(WaitingKeysOfTheStation,               Does.Contain(again["identityId"]!.Value<String>()));
                Assert.That(WaitingKeysOfTheStation.Count(),       Is.EqualTo(8));

            });

        }

        #endregion

        #region WhatTheStationMakes_IsReadInSecurityCtrlr()

        /// <summary>
        /// What the station makes by EnrollCertificate is read in SecurityCtrlr
        /// (white paper "Certificate Enrollment over OCPP", section 7.4).
        /// </summary>
        [Test]
        public void WhatTheStationMakes_IsReadInSecurityCtrlr()
        {

            var node = Station.OCPPv2_1Node;

            String? Read(String Variable)

                => OCPPv2_1.DeviceModel.GetVariables([ new OCPPv2_1.GetVariableData(new OCPPv2_1.Component("SecurityCtrlr"),
                                                                                    new OCPPv2_1.Variable(Variable)) ],
                                                     (name, evse) => node.GetComponentConfigs(name, evse)).Single().AttributeValue;

            Assert.Multiple(() => {
                Assert.That(Read("EnrollableCertificateTypes")?.Split(','),  Is.EquivalentTo(new[] { "ChargingStationCertificate", "ModbusTLSClientCertificate", "ServerCertificate", "SSHKey", "LogUploadSSHKey", "FirmwareDownloadSSHKey", "LogUploadClientCertificate", "FirmwareDownloadClientCertificate", "DNSClientCertificate" }));
                Assert.That(Read("EnrollableKeyAlgorithms")?.Split(','),     Does.Contain("ecdsa-p256").And.Contain("ed25519"));
                Assert.That(Read("EnrollmentExtensions")?.Split(','),        Does.Contain(CertificateEnrollment.ModbusTLS).And.Contain(CertificateEnrollment.NameServer));
                Assert.That(Read("MaxPendingEnrollments"),                   Is.EqualTo("8"));
            });

        }

        #endregion

        private IEnumerable<String> WaitingKeysOfTheStation
            => Station.Certificates.Requests.Select(request => request.Id);

    }

}
