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

using org.GraphDefined.Vanaheimr.Hermod;

using cloud.charging.open.protocols.OCPP;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Certificates;

using I18NString  = org.GraphDefined.Vanaheimr.Illias.I18NString;
using URL         = org.GraphDefined.Vanaheimr.Hermod.HTTP.URL;
using CSMS        = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// EnrollCertificate of a ServerCertificate (white paper "Certificate
    /// Enrollment over OCPP", section 6.2; Key Pins Specification 0.2): the CSMS
    /// has the station make a server key for its OCPP server door or its pages,
    /// beside the keys the listener has, with no start until its certificate
    /// has come - and then with the start and the end of the extension "server".
    /// </summary>
    [TestFixture]
    public class ServerCertificateEnrollmentTests
    {

        #region Data

        private String            directory  = "";
        private IPPort            doorPort;
        private ChargingStation?  station;

        private readonly List<IDisposable> toDispose = [];

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task MakeAStation()
        {

            directory  = TestStations.TemporaryDirectory("server-certificate-enrollment");
            doorPort   = TestPorts.Free();

            var configuration = TestStations.Offline;

            configuration.Add("webSocketServer", new JObject(
                                                     new JProperty("enabled", true),
                                                     new JProperty("port",    doorPort.ToUInt16())
                                                 ));

            station = await TestStations.Started(TestStations.New(directory, configuration, WithDisplay: false), directory);

        }

        [TearDown]
        public async Task TakeItAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            station = null;

            foreach (var disposable in toDispose)
                disposable.Dispose();

            toDispose.Clear();

            TestStations.Remove(directory);

        }

        #endregion

        #region (private) Helpers

        private async Task<CSMS> Registered(String Version)
        {

            var csms = new CSMS();

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create($"A CSMS of OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{csms.Port}/cs001"), "CSMS", true, null, null,
                                                              out var connection, out var error, OCPPVersion: Version),
                        Is.True, error);

            _ = station.SendBootNotifications();

            await Until(() => station.RegistrationJSON()[Version]?["state"]?.Value<String>() == "Accepted",
                        "the station registering",
                        () => $"{station.OutboundConnections.GetValueOrDefault(connection!)}, {station.RegistrationJSON().ToString(Formatting.None)}");

            return csms;

        }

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

        private static async Task Until(Func<Boolean> Condition, String What, Func<String>? Otherwise = null)
        {

            var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);

            while (!Condition())
            {

                if (DateTimeOffset.UtcNow > until)
                    Assert.Fail($"{What} did not happen within 20 s.{(Otherwise is not null ? " " + Otherwise() : "")}");

                await Task.Delay(20);

            }

        }

        private static JObject ServerExtension(JArray Listeners, params JProperty[] More)
        {

            var extension = new JObject(new JProperty("@context",   CertificateEnrollment.Server),
                                        new JProperty("critical",   true),
                                        new JProperty("listeners",  Listeners));

            foreach (var property in More)
                extension.Add(property);

            return extension;

        }

        private static JObject Enroll(Int32 RequestId, JObject? Extension, Boolean WithNames = true)
        {

            var enroll = new JObject(new JProperty("requestId",        RequestId),
                                     new JProperty("certificateType",  CertificateEnrollment.ServerCertificate));

            if (WithNames)
                enroll.Add("subjectAltNames", new JObject(new JProperty("dnsNames",     new JArray("station.example.org")),
                                                          new JProperty("ipAddresses",  new JArray("192.0.2.9"))));

            if (Extension is not null)
                enroll.Add("extensions", new JArray(Extension));

            return enroll;

        }

        private static String ReasonOf(JObject Answer)
            => Answer["statusInfo"]?["reasonCode"]?.Value<String>() ?? "";

        /// <summary>
        /// What a CA made in memory issues for a signing request - with what the
        /// request asked for, or without its extended key usage - and the CA.
        /// </summary>
        private String Issued(String CSR, Boolean AsAServer = true)
        {

            var caKey      = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            toDispose.Add(caKey);

            var caRequest  = new CertificateRequest("CN=Test CSMS server CA", caKey, HashAlgorithmName.SHA256);
            caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));

            var ca         = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(5));
            toDispose.Add(ca);

            var request    = CertificateRequest.LoadSigningRequestPem(CSR, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);

            foreach (var extension in request.CertificateExtensions.ToArray())
                if (extension.Oid?.Value is not ("2.5.29.17" or "2.5.29.15") &&
                    !(AsAServer && extension.Oid?.Value == "2.5.29.37"))
                    request.CertificateExtensions.Remove(extension);

            using var issued = request.Create(ca.SubjectName,
                                              X509SignatureGenerator.CreateForECDsa(caKey),
                                              DateTimeOffset.UtcNow.AddMinutes(-5),
                                              DateTimeOffset.UtcNow.AddDays(200),
                                              Guid.NewGuid().ToByteArray());

            return issued.ExportCertificatePem() + "\n" + ca.ExportCertificatePem();

        }

        private ServerKey? KeyOf(String Listener, String? Id)
            => station!.Certificates.ServerKeys(Listener).FirstOrDefault(key => key.Id == Id);

        #endregion


        #region AServerCertificateIsEnrolled_AndPresentedOnceItsCertificateCame(Version)

        /// <summary>
        /// The CSMS has the station make a server key for its OCPP server door,
        /// with an end: the key is made at once with no start, its key pin is
        /// among those of the door, and it is not presented; the signing request
        /// is signed with it and names the server; the certificate CertificateSigned
        /// brings gives it the end asked for and no start but when it was made -
        /// and the door presents it, over OCPP 2.1 as over OCPP 1.6.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        public async Task AServerCertificateIsEnrolled_AndPresentedOnceItsCertificateCame(String Version)
        {

            await using var csms = await Registered(Version);

            var end      = DateTimeOffset.UtcNow.AddDays(300);
            var endText  = end.ToString("yyyy-MM-ddTHH:mm:ssZ");

            var enrolled = await Asked(csms, "EnrollCertificate", Enroll(71, ServerExtension(new JArray("ocpp"),
                                                                                             new JProperty("ports",       new JArray(doorPort.ToUInt16())),
                                                                                             new JProperty("validUntil",  endText))));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            var keyId    = enrolled["identityId"]?.Value<String>();
            var waiting  = KeyOf("ocpp", keyId);

            Assert.Multiple(() => {
                Assert.That(waiting,                                                                   Is.Not.Null, "no server key of the door was made");
                Assert.That(waiting?.HasNoStartYet,                                                    Is.True,     "the key has a start before its certificate came");
                Assert.That(station!.Certificates.PinnedServerKeys("ocpp").Select(key => key.Id),     Does.Contain(keyId));
                Assert.That(station.Certificates.PresentedServerKey("ocpp")?.Id,                       Is.Not.EqualTo(keyId), "the key is presented in its carrier");
            });

            await Until(() => csms.Requests("SignCertificate").Length == 1, "asking for the certificate in SignCertificate");

            var asked    = (JObject) csms.Requests("SignCertificate")[0][3];
            var csr      = asked["csr"]!.Value<String>()!;
            var request  = CertificateRequest.LoadSigningRequestPem(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
            var names    = request.CertificateExtensions.FirstOrDefault(extension => extension.Oid?.Value == "2.5.29.17");

            Assert.Multiple(() => {
                Assert.That(asked["requestId"]?.Value<Int32>(),           Is.EqualTo(71));
                Assert.That(asked["certificateType"]?.Value<String>(),    Is.EqualTo(CertificateEnrollment.ServerCertificate));
                Assert.That(KeyPin.FromSubjectPublicKeyInfo(request.PublicKey.ExportSubjectPublicKeyInfo()),
                                                                          Is.EqualTo(waiting!.KeyPin), "the request is not of the server key");
                Assert.That(request.SubjectName.Name,                     Does.Contain("station.example.org"));
                Assert.That(names is null ? "" : new X509SubjectAlternativeNameExtension(names.RawData).EnumerateDnsNames().FirstOrDefault(),
                                                                          Is.EqualTo("station.example.org"));
            });

            var signed   = await Asked(csms, "CertificateSigned", new JObject(new JProperty("certificateChain",  Issued(csr)),
                                                                              new JProperty("certificateType",   CertificateEnrollment.ServerCertificate),
                                                                              new JProperty("requestId",         71)));

            Assert.That(signed["status"]?.Value<String>(), Is.EqualTo("Accepted"), signed.ToString(Formatting.None));

            var key      = KeyOf("ocpp", keyId);

            Assert.Multiple(() => {
                Assert.That(key?.HasNoStartYet,                                     Is.False,  "the key got no start once its certificate came");
                Assert.That(key?.ValidFrom,                                         Is.Null,   "the key's start is not when it was made");
                Assert.That(key?.ValidUntil?.ToUnixTimeSeconds(),                   Is.EqualTo(DateTimeOffset.Parse(endText).ToUnixTimeSeconds()));
                Assert.That(station!.Certificates.IssuedFor(key!).Count,            Is.EqualTo(1));
                Assert.That(station.Certificates.PresentedServerKey("ocpp")?.Id,    Is.EqualTo(keyId), "the door does not present the newest valid key");
                Assert.That(station.OCPPConnecting.Enrollments.All,                 Is.Empty);
            });

        }

        #endregion

        #region AServerCertificate_ForWhatTheStationCannotServe_IsRefused()

        /// <summary>
        /// A ServerCertificate with no listener, with two, for a listener the
        /// station has not, on a port it does not listen on, with no names, or
        /// with an end before its start, is refused with InvalidExtension, and
        /// no key is made.
        /// </summary>
        [Test]
        public async Task AServerCertificate_ForWhatTheStationCannotServe_IsRefused()
        {

            await using var csms = await Registered("2.1");

            var noExtension  = await Asked(csms, "EnrollCertificate", Enroll(81, null));
            var two          = await Asked(csms, "EnrollCertificate", Enroll(82, ServerExtension(new JArray("ocpp", "https"))));
            var dns          = await Asked(csms, "EnrollCertificate", Enroll(83, ServerExtension(new JArray("dns"))));
            var otherPort    = await Asked(csms, "EnrollCertificate", Enroll(84, ServerExtension(new JArray("ocpp"), new JProperty("ports", new JArray(1)))));
            var noNames      = await Asked(csms, "EnrollCertificate", Enroll(85, ServerExtension(new JArray("https")), WithNames: false));
            var backwards    = await Asked(csms, "EnrollCertificate", Enroll(86, ServerExtension(new JArray("https"),
                                                                                                 new JProperty("validFrom",   "2027-06-01T00:00:00Z"),
                                                                                                 new JProperty("validUntil",  "2027-01-01T00:00:00Z"))));
            var notATime     = await Asked(csms, "EnrollCertificate", Enroll(87, ServerExtension(new JArray("https"), new JProperty("validFrom", "soon"))));

            Assert.Multiple(() => {
                foreach (var answer in new[] { noExtension, two, dns, otherPort, noNames, backwards, notATime })
                    Assert.That(ReasonOf(answer), Is.EqualTo(CertificateEnrollment.InvalidExtension), answer.ToString(Formatting.None));
                Assert.That(station!.Certificates.ServerKeys("ocpp"),  Is.Empty, "a key was made for what was refused");
                Assert.That(station.Certificates.ServerKeys("web"),    Is.Empty, "a key was made for what was refused");
                Assert.That(station.OCPPConnecting.Enrollments.All,    Is.Empty);
            });

        }

        #endregion

        #region ACertificateThatIsNoServers_IsRejected_AndARefusedSigningRequest_TakesTheKeyAway()

        /// <summary>
        /// A certificate without serverAuth is rejected with MissingExtension
        /// and the key goes on waiting with no start; a signing request the CSMS
        /// refuses takes its key away again - for the pages, "https".
        /// </summary>
        [Test]
        public async Task ACertificateThatIsNoServers_IsRejected_AndARefusedSigningRequest_TakesTheKeyAway()
        {

            await using var csms = await Registered("2.1");

            var enrolled = await Asked(csms, "EnrollCertificate", Enroll(91, ServerExtension(new JArray("https"))));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            var keyId    = enrolled["identityId"]?.Value<String>();

            await Until(() => csms.Requests("SignCertificate").Length == 1, "asking for the certificate in SignCertificate");

            var csr      = csms.Requests("SignCertificate")[0][3]!["csr"]!.Value<String>()!;

            var signed   = await Asked(csms, "CertificateSigned", new JObject(new JProperty("certificateChain",  Issued(csr, AsAServer: false)),
                                                                              new JProperty("certificateType",   CertificateEnrollment.ServerCertificate),
                                                                              new JProperty("requestId",         91)));

            Assert.Multiple(() => {
                Assert.That(signed["status"]?.Value<String>(),          Is.EqualTo("Rejected"));
                Assert.That(ReasonOf(signed),                           Is.EqualTo(CertificateEnrollment.MissingExtension));
                Assert.That(KeyOf("web", keyId)?.HasNoStartYet,         Is.True, "the key is gone, or has a start");
                Assert.That(station!.OCPPConnecting.Enrollments.All,    Has.Count.EqualTo(1));
            });

            csms.RefuseOnce("SignCertificate");

            var again    = await Asked(csms, "EnrollCertificate", Enroll(92, ServerExtension(new JArray("https"))));

            Assert.That(again["status"]?.Value<String>(), Is.EqualTo("Accepted"), again.ToString(Formatting.None));

            await Until(() => csms.Requests("SignCertificate").Length == 2 &&
                              KeyOf("web", again["identityId"]?.Value<String>()) is null &&
                              station!.OCPPConnecting.Enrollments.All.Count == 0,
                        "letting go of the key whose signing request was refused, and of the one it replaced",
                        () => $"keys: {String.Join(", ", station!.Certificates.ServerKeys("web").Select(key => key.Id))}; enrollments: {station.OCPPConnecting.Enrollments.All.Count}");

            Assert.That(station!.Certificates.ServerKeys("web"), Is.Empty, "the key replaced by the second request is still there");

        }

        #endregion

    }

}
