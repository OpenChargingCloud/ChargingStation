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

using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.PKI;

using cloud.charging.open.protocols.WWCP.Node.Certificates;
using org.GraphDefined.Vanaheimr.Hermod;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The station's name server is the DNS over TLS service of its Local Controller, which
    /// it shows the same certificate as its CSMS (white paper "DNS Push for OCPP", section
    /// 7.5): renewed over OCPP, the new one is shown there as well.
    /// </summary>
    public partial class StationCertificateTests
    {

        private readonly List<IAsyncDisposable> disposing = [];

        [TearDown]
        public async Task LetGoOfTheLocalController()
        {

            foreach (var disposable in Enumerable.Reverse(disposing))
                await disposable.DisposeAsync();

            disposing.Clear();

        }

        #region (private) BelowALocalController(Shown) / LetIn(LocalController, Certificate)

        /// <summary>
        /// A Local Controller, asked for names by this station, which shows it the given
        /// identity.
        /// </summary>
        private async Task<DNSPushMoveEndToEndTests.LocalController> BelowALocalController(String Shown)
        {

            var shows        = DNSPushMoveEndToEndTests.Identity("lc.example.org", Server: true);
            certificates.Add(shows);

            Directory.CreateDirectory(directory);

            var (lc, port, _) = await DNSPushMoveEndToEndTests.ALocalController(shows, directory, disposing);

            Assert.That(station!.Certificates.Import(Pem(shows), CertificateKind.TLSRoot, null, "the Local Controller", [ CertificateUsages.DNS ], out _, out var error), Is.True, error);

            Assert.That(station.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                                        { "servers": [ { "address": "127.0.0.1", "port": {{port}}, "transport": "TLS", "certificateId": "{{Shown}}" } ] }
                                                                        """),
                                                          out error),
                        Is.True, error);

            return lc;

        }

        private static void LetIn(DNSPushMoveEndToEndTests.LocalController LocalController, X509Certificate2 Certificate)
            => Assert.That(LocalController.Stations.Logins.TryAddKeyPin(User_Id.Parse("cs001"), KeyPin.FromCertificate(Certificate).ToCurl(), null, null, I18NString.Create("tests"), null, out _, out var error),
                           Is.True, error);

        private String? ShownToTheNameServer
            => station!.NameServerClientCertificateOf(station.DNSServers[0]);

        private async Task<Boolean> ResolvesItsCSMS()
            => (await station!.DNSClient.Query(DNSServiceName.Parse("csms.example.org."), [ DNSResourceRecordTypes.A ], ForceUpdate: true)).Answers.OfType<A>().Any();

        #endregion


        #region ARenewedCertificate_IsShownToTheNameServerAsWell()

        /// <summary>
        /// CertificateSigned brings the next certificate: the name server is shown it, once it
        /// lets it in, and the CSMS is told of the change - while the connection that is up
        /// stays up.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task ARenewedCertificate_IsShownToTheNameServerAsWell(CancellationToken CancellationToken)
        {

            var (connection, keyId, certificate) = await Connected();

            var lc = await BelowALocalController(keyId);

            LetIn(lc, certificate);

            Assert.That(await ResolvesItsCSMS(), Is.True, "not let in with the certificate it was commissioned with");

            await csms!.Ask("TriggerMessage", Trigger("SignChargingStationCertificate"));

            await Until(() => csms.Requests("SignCertificate").Length == 1, "Asking for a certificate in SignCertificate");

            var next = Issued(csms.Requests("SignCertificate")[0][3]["csr"]!.Value<String>()!);

            LetIn(lc, next);

            Assert.That((await csms.Ask("CertificateSigned", Signed(next)))["status"]?.Value<String>(), Is.EqualTo("Accepted"));

            await Until(() => ShownToTheNameServer == IdOf(next), "Showing the name server the new certificate", () => $"It is shown {ShownToTheNameServer}.");

            Assert.That(lc.Stations.Logins.TryRemoveKeyPin(User_Id.Parse("cs001"), KeyPin.FromCertificate(certificate).ToCurl(), out var error), Is.True, error);

            Assert.That(await ResolvesItsCSMS(), Is.True, "the new certificate is not what it is shown");

            await Until(() => csms.Requests("SecurityEventNotification").Any(told => told[3]["type"]?.    Value<String>() == "ReconfigurationOfSecurityParameters" &&
                                                                                     told[3]["techInfo"]?.Value<String>()?.Contains("shown the client certificate") == true &&
                                                                                     told[3]["techInfo"]!.Value<String>()!.Contains("(by renewal)")),
                        "Telling the CSMS that the name server is shown another certificate",
                        () => String.Join("; ", csms.Requests("SecurityEventNotification").Select(told => told[3].ToString(Newtonsoft.Json.Formatting.None))));

            Assert.That(IsConnected(connection), Is.True, "the connection was hung up");

        }

        #endregion

        #region WhatWasNotDoneBeforeAStop_IsDoneOnceItConnects(Days, Follows)

        /// <summary>
        /// The station stopped before its name server let the new certificate in: its
        /// connection shows the new one, its name server still the one before. Within thirty
        /// days of the end of that one it is moved, once the station connects; before, it is
        /// left as it is, as somebody may have chosen it so.
        /// </summary>
        [TestCase( 10, true)]
        [TestCase(100, false)]
        [CancelAfter(120000)]
        public async Task WhatWasNotDoneBeforeAStop_IsDoneOnceItConnects(Int32 Days, Boolean Follows, CancellationToken CancellationToken)
        {

            Kept(ca);

            var (before, old)  = AKeyWithACertificate(Days);
            var (now,    next) = AKeyWithACertificate();

            var connection     = Added(now);
            var lc             = await BelowALocalController(before);

            LetIn(lc, old);
            LetIn(lc, next);

            await Start();

            await Until(() => IsConnected(connection), "Connecting");

            if (Follows)
                await Until(() => ShownToTheNameServer == now, "Showing the name server the certificate that follows", () => $"It is shown {ShownToTheNameServer}.");

            else
            {
                await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken);
                Assert.That(ShownToTheNameServer, Is.EqualTo(before));
            }

            Assert.That(await ResolvesItsCSMS(), Is.True);

        }

        #endregion

    }

}
