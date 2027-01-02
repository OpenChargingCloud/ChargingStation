/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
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

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;

using cloud.charging.open.protocols.OCPP;
using cloud.charging.open.protocols.WWCP.Node.Certificates;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The station shows its name server - the DNS over TLS service of its Local Controller -
    /// a certificate of its own, which no connection shows: a DNSClientCertificate, renewed by
    /// the station itself, or enrolled by its CSMS (white papers "DNS Push for OCPP", section
    /// 7.5, and "Certificate Enrollment over OCPP", section 6.4).
    /// </summary>
    public partial class StationCertificateTests
    {

        #region (private) Helpers

        private const String DNSClientCertificate = CertificateEnrollment.DNSClientCertificate;

        /// <summary>
        /// Connected with its own certificate, good for a year, while its name server is shown
        /// another one, good for the given number of days.
        /// </summary>
        private async Task<(String Connection, String Own, String Shown, X509Certificate2 ShownCertificate, DNSPushMoveEndToEndTests.LocalController LC)> ConnectedBesideAnotherAtItsNameServer(Int32 Days, String Version = "2.1")
        {

            Kept(ca);

            var (own,   _)            = AKeyWithACertificate();
            var (shown, certificate)  = AKeyWithACertificate(Days);

            var connection            = Added(own, Version);
            var lc                    = await BelowALocalController(shown);

            LetIn(lc, certificate);

            await Start();

            await Until(() => IsConnected(connection), "Connecting");

            return (connection, own, shown, certificate, lc);

        }

        private JObject[] Asked(String Type)
            => [.. csms!.Requests("SignCertificate").Select(request => (JObject) request[3]).Where(asked => asked["certificateType"]?.Value<String>() == Type)];

        private static JObject EnrollForNameServers(Int32 RequestId, params String[] Servers)
        {

            var enroll = new JObject(new JProperty("requestId",        RequestId),
                                     new JProperty("certificateType",  DNSClientCertificate));

            if (Servers.Length > 0)
                enroll.Add("extensions", new JArray(new JObject(
                                                        new JProperty("@context",  CertificateEnrollment.NameServer),
                                                        new JProperty("critical",  true),
                                                        new JProperty("servers",   new JArray(Servers))
                                                    )));

            return enroll;

        }

        /// <summary>
        /// What the CA for the stations would make of the key of the given certificate, were it
        /// a server's.
        /// </summary>
        private X509Certificate2 AServers(X509Certificate2 Certificate)
        {

            var request      = new CertificateRequest(new X500DistinguishedName("CN=cs001"), Certificate.PublicKey, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.1") ], true));

            using var caKey  = clientCA.GetECDsaPrivateKey()!;

            var certificate  = request.Create(clientCA.SubjectName, X509SignatureGenerator.CreateForECDsa(caKey), DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(100), Guid.NewGuid().ToByteArray());

            certificates.Add(certificate);

            return certificate;

        }

        #endregion


        #region AnIdentityOnlyTheNameServerIsShown_IsRenewedByTheStation()

        /// <summary>
        /// It runs out within thirty days: once the station connects, it asks for the next one
        /// as a DNSClientCertificate, for the same name - and shows it the name server once that
        /// lets it in. Its connection shows what it showed.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task AnIdentityOnlyTheNameServerIsShown_IsRenewedByTheStation(CancellationToken CancellationToken)
        {

            var (connection, own, shown, old, lc) = await ConnectedBesideAnotherAtItsNameServer(Days: 10);

            await Until(() => Asked(DNSClientCertificate).Length == 1, "Asking for the next certificate of the name server");

            var csr      = Asked(DNSClientCertificate)[0]["csr"]!.Value<String>()!;
            var next     = Issued(csr);

            Assert.Multiple(() => {
                Assert.That(CertificateRequest.LoadSigningRequestPem(csr, HashAlgorithmName.SHA256).SubjectName.Name,  Is.EqualTo("CN=cs001"));
                Assert.That(station!.KeysWaitingForTheirCertificate,                                                   Has.Count.EqualTo(1));
                Assert.That(ShownToTheNameServer,                                                                      Is.EqualTo(shown));
            });

            var answer   = await csms!.Ask("CertificateSigned", Signed(next, DNSClientCertificate));

            Assert.That(answer["status"]?.Value<String>(), Is.EqualTo("Accepted"), answer.ToString(Formatting.None));

            // Not let in yet: it goes on resolving names with the old one.
            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);

            Assert.That(ShownToTheNameServer,     Is.EqualTo(shown));
            Assert.That(await ResolvesItsCSMS(),  Is.True);

            LetIn(lc, next);

            // Asked again a minute later at first; said again, it is asked at once.
            station!.ShowNameServersInstead(shown, IdOf(next));

            await Until(() => ShownToTheNameServer == IdOf(next), "Showing the name server the new certificate", () => $"It is shown {ShownToTheNameServer}.");

            Assert.That(lc.Stations.Logins.TryRemoveKeyPin(User_Id.Parse("cs001"), KeyPin.FromCertificate(old).ToCurl(), out var error), Is.True, error);

            Assert.That(await ResolvesItsCSMS(), Is.True, "the new certificate is not what it is shown");

            Assert.Multiple(() => {
                Assert.That(Entry.CertificateId,                      Is.EqualTo(own),  "the connection was switched to the certificate of the name server");
                Assert.That(IsConnected(connection),                  Is.True);
                Assert.That(csms.Requests("SignCertificate"),         Has.Length.EqualTo(1));
                Assert.That(station.KeysWaitingForTheirCertificate,   Is.Empty);
                Assert.That(WaitingKeys,                              Is.Empty);
            });

        }

        #endregion

        #region ACertificateThatRunsOutWhileTheConnectionStands_IsAskedForOnce(OfTheNameServer)

        /// <summary>
        /// The connection stands, and the certificate it shows, or the one the name server is
        /// shown, comes to run out within thirty days: the station asks for the next one all the
        /// same - once, however often it looks.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(120000)]
        public async Task ACertificateThatRunsOutWhileTheConnectionStands_IsAskedForOnce(Boolean OfTheNameServer, CancellationToken CancellationToken)
        {

            var (connection, _, _)  = await Connected();
            var (due, certificate)  = AKeyWithACertificate(Days: 10);
            var type                = OfTheNameServer ? DNSClientCertificate : "ChargingStationCertificate";

            if (OfTheNameServer)
                LetIn(await BelowALocalController(due), certificate);

            else
                Assert.That(station!.Connections.TrySetCertificate(connection, due, out var error), Is.True, error);

            await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);

            Assert.That(csms!.Requests("SignCertificate"), Is.Empty, "asked for before anybody looked");

            var upSince = station!.ConnectionStates[connection].Since;

            station.CertificatesAreLookedAtEvery = TimeSpan.FromMilliseconds(100);

            await Until(() => Asked(type).Length == 1, "Asking for the next certificate while the connection stands");

            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);

            Assert.Multiple(() => {
                Assert.That(csms.Requests("SignCertificate"),            Has.Length.EqualTo(1));
                Assert.That(station.ConnectionStates[connection].Since,  Is.EqualTo(upSince),  "the connection was made anew");
            });

        }

        #endregion

        #region ACertificateThatDoesNotCome_IsAskedForAnewAfterSevenDays(OfTheNameServer)

        /// <summary>
        /// The CSMS accepted the request, and its certificate does not come: for seven days
        /// the station waits with the key it has, though it asks once a day at most and looks
        /// all the time. Then that key is given up, and the certificate asked for with a new
        /// one: what comes for the first key by then is rejected, and what comes for the
        /// second is taken.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(120000)]
        public async Task ACertificateThatDoesNotCome_IsAskedForAnewAfterSevenDays(Boolean OfTheNameServer, CancellationToken CancellationToken)
        {

            await station!.DisposeAsync();

            clock          = new KioskTests.MovableClock(DateTimeOffset.UtcNow);
            station        = TestStations.New(directory, TestStations.Offline, Clock: clock);

            var type       = OfTheNameServer ? DNSClientCertificate : "ChargingStationCertificate";
            var lc         = (DNSPushMoveEndToEndTests.LocalController?) null;

            // Good for longer than the seven days, so that it is not its end that makes
            // the station ask again.
            if (OfTheNameServer)
                (_, _, _, _, lc) = await ConnectedBesideAnotherAtItsNameServer(Days: 20);

            else
                await Connected(Days: 20);

            await Until(() => Asked(type).Length == 1 && WaitingKeys.Count() == 1, "Asking for the next certificate");

            var first      = WaitingKeys.Single();
            var tooLate    = Issued(Asked(type)[0]["csr"]!.Value<String>()!);

            station.CertificatesAreLookedAtEvery = TimeSpan.FromMilliseconds(100);

            clock.Now     += TimeSpan.FromDays(7) - TimeSpan.FromMinutes(5);

            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);

            Assert.Multiple(() => {
                Assert.That(csms!.Requests("SignCertificate"),  Has.Length.EqualTo(1),         "asked for anew before the seven days were over");
                Assert.That(WaitingKeys,                        Is.EqualTo(new[] { first }));
            });

            clock.Now     += TimeSpan.FromMinutes(10);

            await Until(() => Asked(type).Length == 2, "Asking for the certificate anew once the seven days were over");

            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);

            Assert.Multiple(() => {
                Assert.That(csms!.Requests("SignCertificate"),  Has.Length.EqualTo(2),         "asked for more than once");
                Assert.That(WaitingKeys.ToArray(),              Has.Length.EqualTo(1));
                Assert.That(WaitingKeys,                        Does.Not.Contain(first),       "the key given up waits still");
            });

            var next       = Issued(Asked(type)[1]["csr"]!.Value<String>()!);

            if (lc is not null)
                LetIn(lc, next);

            Assert.That((await csms!.Ask("CertificateSigned", Signed(tooLate, type)))["status"]?.Value<String>(),  Is.EqualTo("Rejected"));
            Assert.That((await csms. Ask("CertificateSigned", Signed(next,    type)))["status"]?.Value<String>(),  Is.EqualTo("Accepted"));

            await Until(() => (OfTheNameServer ? ShownToTheNameServer : Entry.CertificateId) == IdOf(next), "Showing the certificate that came");

            Assert.That(WaitingKeys, Is.Empty);

        }

        #endregion

        #region ACSMSThatKnowsNoSuchType_CostsNothing()

        /// <summary>
        /// The CSMS says no: the key made for it is gone again, and the name server is shown
        /// what it was shown.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task ACSMSThatKnowsNoSuchType_CostsNothing(CancellationToken CancellationToken)
        {

            csms!.SignCertificateStatus = "Rejected";

            var (_, _, shown, _, _) = await ConnectedBesideAnotherAtItsNameServer(Days: 10);

            await Until(() => Asked(DNSClientCertificate).Length == 1 && !WaitingKeys.Any(), "Letting go of the key once the CSMS refused it");

            Assert.Multiple(() => {
                Assert.That(ShownToTheNameServer,                      Is.EqualTo(shown));
                Assert.That(station!.KeysWaitingForTheirCertificate,   Is.Empty);
            });

            Assert.That(await ResolvesItsCSMS(), Is.True);

        }

        #endregion

        #region WhatWasMadeForTheNameServerBeforeAStop_IsShownItOnceItConnects(HasCome)

        /// <summary>
        /// The station stopped after its next certificate for the name server had come, and
        /// before it was let in - or while it still waited for it: no other one is asked for,
        /// and the name server is shown it.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [CancelAfter(120000)]
        public async Task WhatWasMadeForTheNameServerBeforeAStop_IsShownItOnceItConnects(Boolean HasCome, CancellationToken CancellationToken)
        {

            Kept(ca);

            var (own,   _)    = AKeyWithACertificate();
            var (shown, old)  = AKeyWithACertificate(Days: 10);

            Assert.That(station!.Certificates.TryCreateRequest(CertificateKind.TLSIdentity, "cs001", null, null, [ CertificateUsages.DNS ], $"{DNSClientCertificate}, replaces {shown}", out var request, out var error, out _),
                        Is.True, error);

            var next          = Issued(request!.CSR);

            if (HasCome)
                Assert.That(station.Certificates.TryAnswerRequest(next.ExportCertificatePem(), out _, out _, out _, out error, out _), Is.True, error);

            var connection    = Added(own);
            var lc            = await BelowALocalController(shown);

            LetIn(lc, old);
            LetIn(lc, next);

            await Start();

            await Until(() => IsConnected(connection), "Connecting");

            if (!HasCome)
            {

                await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);

                Assert.That(ShownToTheNameServer, Is.EqualTo(shown));
                Assert.That((await csms!.Ask("CertificateSigned", Signed(next, DNSClientCertificate)))["status"]?.Value<String>(), Is.EqualTo("Accepted"));

            }

            await Until(() => ShownToTheNameServer == IdOf(next), "Showing the name server the certificate made for it", () => $"It is shown {ShownToTheNameServer}.");

            Assert.That(csms!.Requests("SignCertificate"), Is.Empty, "another one was asked for");

        }

        #endregion

        #region ACertificateThatIsNotWhatWasAskedFor_IsRejected()

        /// <summary>
        /// The certificate of the name server's key brought as the station's own, one that is a
        /// server's, and one of a key made for something else, are rejected; the key goes on
        /// waiting, and the right one is taken.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task ACertificateThatIsNotWhatWasAskedFor_IsRejected(CancellationToken CancellationToken)
        {

            await ConnectedBesideAnotherAtItsNameServer(Days: 10);

            await Until(() => Asked(DNSClientCertificate).Length == 1, "Asking for the next certificate of the name server");

            var csr        = Asked(DNSClientCertificate)[0]["csr"]!.Value<String>()!;
            var next       = Issued(csr);
            var elsewhere  = Issued(AKey("cs001").CSR);

            var aServers   = AServers(next);

            async Task<String> Said(X509Certificate2 Certificate, String? Type)
            {
                var answer = await csms!.Ask("CertificateSigned", Signed(Certificate, Type));
                return $"{answer["status"]} {ReasonOf(answer)}".Trim();
            }

            Assert.That(await Said(next,       "ChargingStationCertificate"),  Is.EqualTo("Rejected InvalidCertificate"));
            Assert.That(await Said(aServers,   DNSClientCertificate),          Is.EqualTo("Rejected MissingExtension"));
            Assert.That(await Said(elsewhere,  DNSClientCertificate),          Is.EqualTo("Rejected InvalidCertificate"));

            Assert.That(station!.KeysWaitingForTheirCertificate,               Has.Count.EqualTo(1));

            Assert.That(await Said(next,       null),                          Is.EqualTo("Accepted"), "a CertificateSigned that names no type is told by its key");

        }

        #endregion

        #region EnrollCertificate_GivesANameServerItsFirstCertificate_AndTheNext(Version)

        /// <summary>
        /// A name server that is shown none: the CSMS names it by its id, and it is shown the
        /// certificate the station's new key gets. The next one is enrolled without naming it, as
        /// it is the only one that is shown a certificate. Over OCPP 2.1 as over OCPP 1.6.
        /// </summary>
        [TestCase("2.1")]
        [TestCase("1.6")]
        [CancelAfter(120000)]
        public async Task EnrollCertificate_GivesANameServerItsFirstCertificate_AndTheNext(String Version, CancellationToken CancellationToken)
        {

            var (_, own, _)  = await Connected(Version: Version);
            var lc           = await BelowALocalController(own);

            Assert.That(station!.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                                         { "servers": [ { "id": "lc",    "address": "127.0.0.1", "port": {{station.DNSServers[0].Port}}, "transport": "TLS", "certificateId": null },
                                                                                        { "id": "plain", "address": "127.0.0.1", "port": 9,                              "transport": "UDP" } ] }
                                                                         """), out var error),
                        Is.True, error);

            Assert.That(ShownToTheNameServer, Is.Null);

            foreach (var (servers, what) in new[] { (Array.Empty<String>(), "none is named, and none is shown one"), ([ "elsewhere" ], "no such name server"), ([ "plain" ], "not over TLS") })
            {
                var refused = await csms!.Ask("EnrollCertificate", EnrollForNameServers(70, servers));
                Assert.That(ReasonOf(refused), Is.EqualTo(CertificateEnrollment.InvalidExtension), $"{what}: {refused.ToString(Formatting.None)}");
            }

            Assert.That(WaitingKeys, Is.Empty, "a key was made for what was refused");

            async Task<String> Enrolled(Int32 RequestId, params String[] Servers)
            {

                var before   = Asked(DNSClientCertificate).Length;
                var enrolled = await csms!.Ask("EnrollCertificate", EnrollForNameServers(RequestId, Servers));

                Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

                await Until(() => Asked(DNSClientCertificate).Length == before + 1, "Asking for the certificate in SignCertificate");

                var asked    = Asked(DNSClientCertificate).Last();

                Assert.That(asked["requestId"]?.Value<Int32>(), Is.EqualTo(RequestId));

                var next     = Issued(asked["csr"]!.Value<String>()!);

                LetIn(lc, next);

                var signed   = Signed(next, DNSClientCertificate);
                signed.Add("requestId", RequestId);

                var answer   = await csms.Ask("CertificateSigned", signed);

                Assert.That(answer["status"]?.Value<String>(), Is.EqualTo("Accepted"), answer.ToString(Formatting.None));

                await Until(() => ShownToTheNameServer == IdOf(next), "Showing the name server the enrolled certificate", () => $"It is shown {ShownToTheNameServer}.");

                Assert.That(await ResolvesItsCSMS(), Is.True);

                return IdOf(next);

            }

            await Enrolled(71, "LC");
            await Enrolled(72);

            Assert.Multiple(() => {
                Assert.That(Entry.CertificateId,                     Is.EqualTo(own),  "the connection was switched to the certificate of the name server");
                Assert.That(station.OCPPConnecting.Enrollments.All,  Is.Empty);
                Assert.That(WaitingKeys,                             Is.Empty);
            });

        }

        #endregion

        #region OverOCPP16_TheStationAsksOnlyWhereItIsTold()

        /// <summary>
        /// A station asks by itself in the SignCertificate of OCPP 2.1 alone: over OCPP 1.6 the
        /// certificate of its name server runs out within thirty days, and nothing is asked for
        /// until its central system says EnrollCertificate. A central system that then refuses
        /// the request costs nothing; and of what it signs, only a TLS client's certificate,
        /// brought under its own number and type, is taken and shown.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task OverOCPP16_TheStationAsksOnlyWhereItIsTold(CancellationToken CancellationToken)
        {

            var (_, own, shown, _, lc) = await ConnectedBesideAnotherAtItsNameServer(Days: 10, Version: "1.6");

            await Until(() => station!.RegistrationStateOf(Entry.Id) == "Accepted", "Being accepted by the central system");

            station!.CertificatesAreLookedAtEvery = TimeSpan.FromMilliseconds(100);

            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);

            Assert.Multiple(() => {
                Assert.That(csms!.Requests("SignCertificate"),  Is.Empty,  "asked for by itself over OCPP 1.6");
                Assert.That(WaitingKeys,                        Is.Empty);
                Assert.That(station.Log.Recent(500).Select(entry => entry.Message).Where(said => said.Contains("A certificate for the name servers")),
                                                                Is.Empty,  "a key was made for a request nobody could be sent");
            });

            // Refused: the key is gone again, and the name server is shown what it was shown.
            csms!.SignCertificateStatus = "Rejected";

            Assert.That((await csms.Ask("EnrollCertificate", EnrollForNameServers(80)))["status"]?.Value<String>(), Is.EqualTo("Accepted"));

            await Until(() => Asked(DNSClientCertificate).Length == 1 && !WaitingKeys.Any() && station.OCPPConnecting.Enrollments.All.Count == 0,
                        "Letting go of the key once the central system refused it");

            Assert.That(ShownToTheNameServer, Is.EqualTo(shown));

            // Promised.
            csms.SignCertificateStatus = "Accepted";

            Assert.That((await csms.Ask("EnrollCertificate", EnrollForNameServers(81)))["status"]?.Value<String>(), Is.EqualTo("Accepted"));

            await Until(() => Asked(DNSClientCertificate).Length == 2, "Asking for the certificate in SignCertificate");

            var asked = Asked(DNSClientCertificate)[1];
            var next  = Issued(asked["csr"]!.Value<String>()!);

            Assert.That(asked["requestId"]?.Value<Int32>(), Is.EqualTo(81));

            async Task<String?> Said(X509Certificate2 Certificate, String Type, Int32 RequestId)
            {
                var signed = Signed(Certificate, Type);
                signed.Add("requestId", RequestId);
                return (await csms.Ask("CertificateSigned", signed))["status"]?.Value<String>();
            }

            Assert.That(await Said(next,            "ModbusTLSClientCertificate",  81),  Is.EqualTo("Rejected"),  "of another type");
            Assert.That(await Said(next,            DNSClientCertificate,          80),  Is.EqualTo("Rejected"),  "under the number of the request that was refused");
            Assert.That(await Said(AServers(next),  DNSClientCertificate,          81),  Is.EqualTo("Rejected"),  "a server's");

            Assert.That(WaitingKeys.ToArray(), Has.Length.EqualTo(1), "the key waits no longer");

            LetIn(lc, next);

            Assert.That(await Said(next,            DNSClientCertificate,          81),  Is.EqualTo("Accepted"));

            await Until(() => ShownToTheNameServer == IdOf(next), "Showing the name server the enrolled certificate", () => $"It is shown {ShownToTheNameServer}.");

            Assert.That(await ResolvesItsCSMS(), Is.True);

            Assert.Multiple(() => {
                Assert.That(Entry.CertificateId,                     Is.EqualTo(own),  "the connection was switched to the certificate of the name server");
                Assert.That(station.OCPPConnecting.Enrollments.All,  Is.Empty);
                Assert.That(WaitingKeys,                             Is.Empty);
            });

        }

        #endregion

    }

}
