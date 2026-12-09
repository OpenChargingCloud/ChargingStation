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

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.OCPP;
using cloud.charging.open.protocols.WWCP.Node.Connections;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// EnrollCertificate of an SSHKey (white paper "Certificate Enrollment over
    /// OCPP", section 5.2): the station makes a next key of the purpose Station
    /// and shows it in SignSSHKey with the request id, as a rotation of its own
    /// does, and SSHKeySigned with that request id ends the enrollment.
    /// </summary>
    public partial class ConnectingOverSSHTests
    {

        private static JObject EnrollSSH(Int32 RequestId, params JProperty[] More)
        {

            var enroll = new JObject(new JProperty("requestId",        RequestId),
                                     new JProperty("certificateType",  CertificateEnrollment.SSHKey));

            foreach (var property in More)
                enroll.Add(property);

            return enroll;

        }

        private static JProperty SSHExtension(String Purpose)

            => new ("extensions", new JArray(new JObject(new JProperty("@context",  CertificateEnrollment.SSH),
                                                         new JProperty("critical",  true),
                                                         new JProperty("purpose",   Purpose))));


        #region AnSSHKeyIsEnrolled_AndSSHKeySignedWithItsRequestIdEndsIt()

        /// <summary>
        /// The next key is shown in SignSSHKey with the request id of the
        /// EnrollCertificate; the station signs in with the current one until
        /// SSHKeySigned confirms the next under that request id, which ends the
        /// enrollment. A key of another algorithm, one of the purpose NTS, and
        /// one with a name are refused.
        /// </summary>
        [Test]
        public async Task AnSSHKeyIsEnrolled_AndSSHKeySignedWithItsRequestIdEndsIt()
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error, SshHostKey: csms!.Fingerprint),
                        Is.True, error);

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                        "Connecting over SSH", () => SaidOf(id!));

            var rsa       = (JObject) (await csms.Ask("EnrollCertificate", EnrollSSH(70, new JProperty("keyAlgorithm", "rsa-3072"))))[2]!;
            var nts       = (JObject) (await csms.Ask("EnrollCertificate", EnrollSSH(71, SSHExtension("NTS"))))[2]!;
            var named     = (JObject) (await csms.Ask("EnrollCertificate", EnrollSSH(72, new JProperty("subject", new JObject(new JProperty("organizationalUnitName", "x"))))))[2]!;

            Assert.Multiple(() => {
                Assert.That(rsa  ["statusInfo"]?["reasonCode"]?.Value<String>(),  Is.EqualTo(CertificateEnrollment.KeyAlgorithmNotSupported), rsa.  ToString(Formatting.None));
                Assert.That(nts  ["statusInfo"]?["reasonCode"]?.Value<String>(),  Is.EqualTo(CertificateEnrollment.InvalidExtension),         nts.  ToString(Formatting.None));
                Assert.That(named["statusInfo"]?["reasonCode"]?.Value<String>(),  Is.EqualTo(CertificateEnrollment.InvalidExtension),         named.ToString(Formatting.None));
                Assert.That(csms.Requests("SignSSHKey"),                          Is.Empty, "a key was shown for what was refused");
            });

            var before    = station.SshKey.PublicKeyLine;
            var enrolled  = (JObject) (await csms.Ask("EnrollCertificate", EnrollSSH(73, SSHExtension("Station"))))[2]!;

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            await Until(() => csms.Requests("SignSSHKey").Length > 0, "A SignSSHKey");

            var shown     = csms.Requests("SignSSHKey")[0][3]!;
            var next      = shown.Value<String>("publicKey")!;

            Assert.Multiple(() => {
                Assert.That(enrolled["identityId"]?.Value<String>(),     Is.EqualTo("ssh:Station"));
                Assert.That(shown.Value<String>("purpose"),              Is.EqualTo("Station"));
                Assert.That(shown.Value<Int32?>("requestId"),            Is.EqualTo(73));
                Assert.That(next,                                        Is.Not.EqualTo(before));
                Assert.That(station.SshKey.PublicKeyLine,                Is.EqualTo(before), "The next key signed in before it was confirmed.");
                Assert.That(station.OCPPConnecting.Enrollments.All.Select(pending => pending.RequestId),  Is.EqualTo(new[] { 73 }));
            });

            var signed    = await csms.Ask("SSHKeySigned", new JObject(new JProperty("purpose",    "Station"),
                                                                       new JProperty("publicKey",  next),
                                                                       new JProperty("requestId",  73)));

            Assert.Multiple(() => {
                Assert.That(signed[2]!.Value<String>("status"),          Is.EqualTo("Accepted"), signed.ToString());
                Assert.That(station.SshKey.PublicKeyLine!.Split(' ')[1], Is.EqualTo(next.Split(' ')[1]), "The confirmed key was not taken.");
                Assert.That(station.OCPPConnecting.Enrollments.All,      Is.Empty, "the enrollment still waits once its key was confirmed");
            });

        }

        #endregion

        #region AFileServersKeyIsEnrolled_AndRotated_BySSHKeySignedWithItsRequestId()

        private static JObject EnrollFileServerKey(Int32 RequestId, String CertificateType, String? Peer, String? Login)
        {

            var enroll = new JObject(new JProperty("requestId",        RequestId),
                                     new JProperty("certificateType",  CertificateType));

            if (Peer is not null || Login is not null)
            {

                var extension = new JObject(new JProperty("@context",  CertificateEnrollment.FileServer),
                                            new JProperty("critical",  true));

                if (Peer  is not null) extension.Add("peer",  Peer);
                if (Login is not null) extension.Add("login", Login);

                enroll.Add("extensions", new JArray(extension));

            }

            return enroll;

        }

        /// <summary>
        /// "Certificate Enrollment over OCPP", section 5.2, and "SFTP for Logfile
        /// Uploads and Firmware Downloads", section 9.3: a LogUploadSSHKey makes
        /// a key of the login the extension names - in place of one nobody
        /// confirmed, beside one that is in use - shows it in SignSSHKey with the
        /// peer, the login and the request id, and SSHKeySigned under that
        /// request id makes it the key and ends the enrollment. A file server
        /// or a login that is none, a missing extension, and a key for downloads
        /// from a server used for uploads only are refused.
        /// </summary>
        [Test]
        public async Task AFileServersKeyIsEnrolled_AndRotated_BySSHKeySignedWithItsRequestId()
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error, SshHostKey: csms!.Fingerprint),
                        Is.True, error);

            await Start();
            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                        "Connecting over SSH", () => SaidOf(id!));

            var held = await station.TryUpdateSSHPeers(peers => JArray.Parse($$"""
                           [ {
                               "id":             "files",
                               "address":        "logs.example.org",
                               "hostKeyPins":    [ "SHA256:{{new String('A', 43)}}" ],
                               "fileTransfers":  { "directions": [ "upload" ], "users": [ "cs001", "cs001-fw" ], "uploadPaths": [ "/upload/" ] }
                           } ]
                           """));

            Assert.That(held.Error, Is.Null);

            var cs001     = User_Id.Parse("cs001");

            String Reason(JArray Answer)
                => Answer[2]?["statusInfo"]?["reasonCode"]?.Value<String>() ?? "";

            var noExtension  = await csms.Ask("EnrollCertificate", EnrollFileServerKey(80, CertificateEnrollment.LogUploadSSHKey,        null,      null));
            var noServer     = await csms.Ask("EnrollCertificate", EnrollFileServerKey(81, CertificateEnrollment.LogUploadSSHKey,        "nowhere", "cs001"));
            var noLogin      = await csms.Ask("EnrollCertificate", EnrollFileServerKey(82, CertificateEnrollment.LogUploadSSHKey,        "files",   "somebody"));
            var notThatWay   = await csms.Ask("EnrollCertificate", EnrollFileServerKey(83, CertificateEnrollment.FirmwareDownloadSSHKey, "files",   "cs001"));

            Assert.Multiple(() => {
                foreach (var answer in new[] { noExtension, noServer, noLogin, notThatWay })
                    Assert.That(Reason(answer), Is.EqualTo(CertificateEnrollment.InvalidExtension), answer.ToString(Formatting.None));
                Assert.That(csms.Requests("SignSSHKey"), Is.Empty, "a key was shown for what was refused");
            });

            // A key nobody confirmed: a new one in its place.
            var unconfirmed = station.FileTransferPublicKey("files", cs001);
            var enrolled    = (JObject) (await csms.Ask("EnrollCertificate", EnrollFileServerKey(84, CertificateEnrollment.LogUploadSSHKey, "files", "cs001")))[2]!;

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            await Until(() => csms.Requests("SignSSHKey").Length == 1, "A SignSSHKey");

            var shown     = csms.Requests("SignSSHKey")[0][3]!;
            var first     = shown.Value<String>("publicKey")!;

            Assert.Multiple(() => {
                Assert.That(enrolled["identityId"]?.Value<String>(),            Is.EqualTo("sftp:files:cs001"));
                Assert.That(shown.Value<String>("purpose"),                     Is.EqualTo("SFTP"));
                Assert.That(shown.Value<String>("peer"),                        Is.EqualTo("files"));
                Assert.That(shown.Value<String>("login"),                       Is.EqualTo("cs001"));
                Assert.That(shown.Value<Int32?>("requestId"),                   Is.EqualTo(84));
                Assert.That(first,                                              Is.Not.EqualTo(unconfirmed), "the key nobody confirmed was not replaced");
                Assert.That(first,                                              Is.EqualTo(station.FileTransferPublicKey("files", cs001)));
                Assert.That(station.FileTransferKeyState("files", cs001),       Is.EqualTo("Unconfirmed"));
            });

            JObject Signed(String PublicKey, Int32 RequestId)
                => new (new JProperty("purpose",    "SFTP"),
                        new JProperty("publicKey",  PublicKey),
                        new JProperty("peer",       "files"),
                        new JProperty("login",      "cs001"),
                        new JProperty("requestId",  RequestId));

            var signed    = await csms.Ask("SSHKeySigned", Signed(first, 84));

            Assert.Multiple(() => {
                Assert.That(signed[2]!.Value<String>("status"),                 Is.EqualTo("Accepted"), signed.ToString());
                Assert.That(station.FileTransferKeyState("files", cs001),       Is.EqualTo("Confirmed"));
                Assert.That(station.OCPPConnecting.Enrollments.All,             Is.Empty, "the enrollment still waits once its key was confirmed");
            });

            // A key in use: the next one waits beside it.
            var again     = (JObject) (await csms.Ask("EnrollCertificate", EnrollFileServerKey(85, CertificateEnrollment.LogUploadSSHKey, "files", "cs001")))[2]!;

            Assert.That(again["status"]?.Value<String>(), Is.EqualTo("Accepted"), again.ToString(Formatting.None));

            await Until(() => csms.Requests("SignSSHKey").Length == 2, "A second SignSSHKey");

            var next      = csms.Requests("SignSSHKey")[1][3]!.Value<String>("publicKey")!;

            Assert.Multiple(() => {
                Assert.That(next,                                                    Is.Not.EqualTo(first));
                Assert.That(next,                                                    Is.EqualTo(station.FileTransferPendingPublicKey("files", cs001)));
                Assert.That(station.FileTransferPublicKey("files", cs001),           Is.EqualTo(first), "the key in use changed before the next one was confirmed");
                Assert.That(station.FileTransferKeyState("files", cs001),            Is.EqualTo("Rotating"));
            });

            var rotated   = await csms.Ask("SSHKeySigned", Signed(next, 85));

            Assert.Multiple(() => {
                Assert.That(rotated[2]!.Value<String>("status"),                     Is.EqualTo("Accepted"), rotated.ToString());
                Assert.That(station.FileTransferPublicKey("files", cs001),           Is.EqualTo(next));
                Assert.That(station.FileTransferPendingPublicKey("files", cs001),    Is.Null);
                Assert.That(station.FileTransferKeyState("files", cs001),            Is.EqualTo("Confirmed"));
                Assert.That(station.OCPPConnecting.Enrollments.All,                  Is.Empty);
            });

        }

        #endregion

    }

}
