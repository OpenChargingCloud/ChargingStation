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

using System.Globalization;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.PKI;
using org.GraphDefined.Vanaheimr.Hermod.Modbus;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.WWCP.Node.Web;
using cloud.charging.open.protocols.WWCP.Node.SecureShell;

using cloud.charging.open.protocols.OCPP;
using cloud.charging.open.protocols.OCPP.Node;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// EnrollCertificate (white paper "Certificate Enrollment over OCPP"): a CSMS
    /// has this station make a key that never leaves it, and the station asks for
    /// its certificate in SignCertificate - or shows an SSH key in SignSSHKey -
    /// with the request id of the EnrollCertificate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Enrolled here: the station's own client certificate towards its CSMS, the
    /// client certificates of the meters read over Modbus/TLS, and its SSH key of
    /// the purpose Station. What every node checks alike - the type, the critical
    /// extensions, the subject - the bridge of WWCP_OCPP_Node has checked before.
    /// </para>
    /// <para>
    /// A key waits among the store's signing requests, at most
    /// <see cref="CertificateEnrollment.MaxPendingEnrollments"/> of them, one per
    /// type and target, for seven days (section 8.3) - counted together with the
    /// SSH keys in <see cref="OCPPConnecting.Enrollments"/>.
    /// </para>
    /// </remarks>
    public partial class ChargingStation : ICertificateEnrollmentNode
    {

        #region Properties

        /// <summary>
        /// The certificate types this station makes keys for.
        /// </summary>
        public IReadOnlyList<String> EnrollableCertificateTypes { get; }

            = [
                  CertificateEnrollment.ChargingStationCertificate,
                  CertificateEnrollment.ModbusTLSClientCertificate,
                  CertificateEnrollment.ServerCertificate,
                  CertificateEnrollment.SSHKey,
                  CertificateEnrollment.LogUploadSSHKey,
                  CertificateEnrollment.FirmwareDownloadSSHKey,
                  CertificateEnrollment.LogUploadClientCertificate,
                  CertificateEnrollment.FirmwareDownloadClientCertificate
              ];

        /// <summary>
        /// The key algorithms this station makes keys of: those of its certificate
        /// store, and Ed25519 for its SSH key.
        /// </summary>
        public IReadOnlyList<String> EnrollableKeyAlgorithms
            => [.. KeyAlgorithm.All.Select(algorithm => algorithm.Id).Append("ed25519").Distinct()];

        /// <summary>
        /// The JSON-LD contexts of the extensions this station understands.
        /// </summary>
        public IReadOnlyList<String> EnrollmentExtensions { get; }

            = [
                  CertificateEnrollment.KeyStorage,
                  CertificateEnrollment.KeyUsage,
                  CertificateEnrollment.ModbusTLS,
                  CertificateEnrollment.Server,
                  CertificateEnrollment.SSH,
                  CertificateEnrollment.FileServer
              ];

        /// <summary>
        /// How long after its EnrollCertificate was answered the signing request
        /// goes out: long enough for the answer to be on its way first.
        /// </summary>
        internal TimeSpan SigningRequestFollowsAfter { get; set; } = TimeSpan.FromMilliseconds(250);

        #endregion


        #region UnderstandsExtension(CertificateType, Context)

        /// <summary>
        /// Whether this station understands the extension of the given context
        /// for the given certificate type.
        /// </summary>
        public Boolean UnderstandsExtension(String  CertificateType,
                                            String  Context)

            => Context switch {
                   CertificateEnrollment.KeyStorage  => true,
                   CertificateEnrollment.KeyUsage    => !CertificateEnrollment.IsSSHKey(CertificateType),
                   CertificateEnrollment.ModbusTLS   => CertificateType == CertificateEnrollment.ModbusTLSClientCertificate,
                   CertificateEnrollment.Server      => CertificateType == CertificateEnrollment.ServerCertificate,
                   CertificateEnrollment.SSH         => CertificateType == CertificateEnrollment.SSHKey,
                   CertificateEnrollment.FileServer  => CertificateType is CertificateEnrollment.LogUploadSSHKey            or CertificateEnrollment.FirmwareDownloadSSHKey or
                                                                           CertificateEnrollment.LogUploadClientCertificate or CertificateEnrollment.FirmwareDownloadClientCertificate,
                   _                                 => false
               };

        #endregion

        #region EnrollCertificateAsync(Ask, CancellationToken = default)

        /// <summary>
        /// Make the key a CSMS asks for, and have its signing request follow.
        /// </summary>
        public Task<CertificateEnrollmentResult> EnrollCertificateAsync(CertificateEnrollmentAsk  Ask,
                                                                        CancellationToken         CancellationToken   = default)
        {

            LetGoOfExpiredEnrollments();

            var storage = Ask.Extension(CertificateEnrollment.KeyStorage)?.Text("secureElement");

            if (storage is not null and not ("required" or "preferred" or "none"))
                return Refused(CertificateEnrollment.InvalidExtension,
                               $"'{storage}' is not how a key is kept: secureElement is required, preferred or none.");

            if (storage == "required")
                return Refused(CertificateEnrollment.NoSecureKeyStorage,
                               "This station has no secure element: its keys are kept in its certificate store.");

            return Ask.CertificateType switch {
                       CertificateEnrollment.ChargingStationCertificate  => Task.FromResult(EnrollStationCertificate(Ask)),
                       CertificateEnrollment.ModbusTLSClientCertificate  => Task.FromResult(EnrollMeterCertificate  (Ask)),
                       CertificateEnrollment.ServerCertificate           => Task.FromResult(EnrollServerCertificate (Ask)),
                       CertificateEnrollment.SSHKey                      => Task.FromResult(EnrollSSHKey            (Ask)),
                       CertificateEnrollment.LogUploadSSHKey             => Task.FromResult(EnrollFileServerSSHKey  (Ask)),
                       CertificateEnrollment.FirmwareDownloadSSHKey      => Task.FromResult(EnrollFileServerSSHKey  (Ask)),
                       CertificateEnrollment.LogUploadClientCertificate        => Task.FromResult(EnrollFileServerClientCertificate(Ask)),
                       CertificateEnrollment.FirmwareDownloadClientCertificate => Task.FromResult(EnrollFileServerClientCertificate(Ask)),
                       _                                                 => Refused(CertificateEnrollment.UnknownCertificateType,
                                                                                    $"This station enrolls no {Ask.CertificateType}.")
                   };

        }

        private static Task<CertificateEnrollmentResult> Refused(String ReasonCode, String Why)
            => Task.FromResult(CertificateEnrollmentResult.Reject(ReasonCode, Why));

        #endregion


        #region (private) EnrollStationCertificate(Ask)

        /// <summary>
        /// The station's own client certificate towards its CSMS: as a renewal of
        /// its own (use cases A02/A03 of OCPP 2.1), with the key, the names and the
        /// request id the CSMS asked for - and the connections that showed the
        /// certificate replaced show the new one from their next connect on.
        /// </summary>
        private CertificateEnrollmentResult EnrollStationCertificate(CertificateEnrollmentAsk Ask)
        {

            if (Ask.Version != OCPPVersion.OCPP2_1)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.UnknownCertificateType,
                                                          "This station shows a ChargingStationCertificate on its wss:// connections as OCPP 2.1 only: over OCPP 1.6 it enrolls ModbusTLSClientCertificate.");

            if (!TryAlgorithm(Ask, out var algorithm, out var refused) ||
                !TryKeyUsages(Ask, out var keyUsages, out var extendedKeyUsages, out refused))
                return refused!;

            var candidates = ConnectionsShowingACertificate();

            if (candidates.Length == 0)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.UnknownCertificateType,
                                                          "This station makes no wss:// connection as OCPP 2.1 a certificate could be shown on.");

            // The certificate replaced names the connections; without, those
            // that show the same as the first.
            String? replaces = null;

            if (Ask.Replaces is CertificateHash hash)
            {

                if (IdentityOf(hash, CertificateKind.TLSIdentity) is not CertificateEntry replaced ||
                    !candidates.Any(connection => connection.CertificateId == replaced.Id))
                {
                    return CertificateEnrollmentResult.Reject(CertificateEnrollment.UnknownCertificate,
                                                              $"No connection of this station shows the certificate of serial number {hash.SerialNumber}.");
                }

                replaces = replaced.Id;

            }
            else
                replaces = candidates[0].CertificateId;

            var connections = candidates.Where (connection => connection.CertificateId == replaces &&
                                                              (replaces is not null || connection.Id == candidates[0].Id)).
                                         Select(connection => connection.Id).
                                         ToArray();

            var before   = Certificates.Get(replaces, CertificateKind.TLSIdentity);
            var subject  = WithMoreOf(before?.Subject ?? IdentityOf(candidates[0]) ?? cs02.Id.ToString(), Ask.Subject);
            var target   = replaces ?? $"connection:{candidates[0].Id}";

            if (!OCPPConnecting.Enrollments.CanTake(Ask.CertificateType, target))
                return TooMany();

            if (!Certificates.TryCreateRequest(CertificateKind.TLSIdentity,
                                               subject,
                                               algorithm ?? KeyAlgorithmOf(before),
                                               new CertificateRequestAsks(null, null, keyUsages, extendedKeyUsages, Ask.SubjectAltNames?.DNSNames.Concat(Ask.SubjectAltNames.IPAddresses)),
                                               UsagesOf(before),
                                               null,
                                               out var request,
                                               out var error,
                                               out var notSaved))
            {
                return CertificateEnrollmentResult.Reject(notSaved ? "InternalError" : CertificateEnrollment.InvalidExtension,
                                                          $"No key could be made for '{subject}': {error}");
            }

            // One at a time for what it replaces, as a renewal of its own.
            foreach (var waiting in pendingStationCertificates.Values.Where(waiting => waiting.Replaces == replaces).ToArray())
                if (pendingStationCertificates.TryRemove(waiting.KeyId, out _) && !waiting.ByHand)
                    Certificates.TryRemoveRequest(waiting.KeyId, out _, out _);

            if (!KeepWaiting(Ask, target, request.Id))
                return TooMany();

            var pending = new PendingStationCertificate(request.Id,
                                                        replaces,
                                                        connections,
                                                        Ask.RequestId,
                                                        TimeProvider.GetUtcNow());

            pendingStationCertificates[pending.KeyId] = pending;

            var csr = request.CSR;

            SendLater(Ask, async () => {

                var response = await cs02.OCPP.OUT.SignCertificate(
                                         new OCPPv2_1.CS.SignCertificateRequest(
                                             SourceRouting.To(NetworkingNode_Id.CSMS),
                                             Ask.RequestId,
                                             csr,
                                             OCPPv2_1.CertificateSigningUse.ChargingStationCertificate
                                         )
                                     );

                if (response.Status != OCPPv2_1.GenericStatus.Accepted)
                {
                    GiveUpOn(pending);
                    return $"{OCPPv2_1.GenericStatusExtensions.AsText(response.Status)}{(response.StatusInfo is not null ? $" ({response.StatusInfo.ReasonCode})" : "")}";
                }

                return null;

            });

            Log.Notice($"The CSMS had this station make the key {request.Id} for its own certificate by EnrollCertificate {Ask.RequestId}" +
                       (replaces is not null ? $", to replace {replaces}" : "") +
                       $". {(connections.Length == 1 ? "The connection goes" : $"{connections.Length} connections go")} on as before until CertificateSigned brings it.",
                       "ocpp", "certificates", "security");

            return CertificateEnrollmentResult.Accept(request.Id);

        }

        #endregion

        #region (private) EnrollMeterCertificate(Ask)

        /// <summary>
        /// A client certificate with a SunSpec role for the meters read over
        /// Modbus/TLS (white paper "Secure Modbus", section 9.4): once its
        /// certificate comes, the meters of the extension's EVSEs take it as their
        /// ReadIdentity, WriteIdentity, or both.
        /// </summary>
        private CertificateEnrollmentResult EnrollMeterCertificate(CertificateEnrollmentAsk Ask)
        {

            if (Ask.Extension(CertificateEnrollment.ModbusTLS) is not EnrollmentExtension modbus)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"A ModbusTLSClientCertificate says its SunSpec role in the extension '{CertificateEnrollment.ModbusTLS}'.");

            var role = modbus.Text("role");

            // "ReadOnly" as the white paper's example writes it, "ReadOnlySunSpec"
            // as the role extension does.
            if (role is not null && !SunSpecRoles.IsMandatoryRole(role) && SunSpecRoles.IsMandatoryRole(role + "SunSpec"))
                role += "SunSpec";

            if (!SunSpecRoles.IsMandatoryRole(role))
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"'{role}' is none of the SunSpec roles a meter knows: {String.Join(", ", SunSpecRoles.AllMandatory)}.");

            var use = modbus.Text("use") ?? "read";

            if (use is not ("read" or "write" or "both"))
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"'{use}' is not what a meter uses an identity for: read, write or both.");

            if (modbus.Integers("evses") is not IReadOnlyList<Int64> evseNumbers)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          "The EVSEs of a ModbusTLSClientCertificate are an array of numbers.");

            var evses = new SortedSet<Byte>();

            foreach (var number in evseNumbers)
            {

                if (number is < 0 or > Byte.MaxValue || !EVSEs.Any(evse => evse.Id == number))
                    return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                              $"This station has no EVSE {number}.");

                if (metersFile.MeterOf((Byte) number) is null)
                    return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                              $"No meter is read at EVSE {number}.");

                evses.Add((Byte) number);

            }

            if (!TryAlgorithm(Ask, out var algorithm, out var refused) ||
                !TryKeyUsages(Ask, out var keyUsages, out var extendedKeyUsages, out refused))
                return refused!;

            if (Ask.Replaces is CertificateHash hash && IdentityOf(hash, CertificateKind.TLSIdentity) is null)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.UnknownCertificate,
                                                          $"This station has no TLS identity of serial number {hash.SerialNumber}.");

            var target  = $"meters:{String.Join(",", evses)}:{use}";

            if (!OCPPConnecting.Enrollments.CanTake(Ask.CertificateType, target))
                return TooMany();

            var subject = Ask.Subject is CertificateSubject asked && !asked.IsEmpty
                              ? DistinguishedName(asked)
                              : $"{cs02.Id}-meter";

            if (!Certificates.TryCreateRequest(CertificateKind.TLSIdentity,
                                               subject,
                                               algorithm,
                                               new CertificateRequestAsks(CSRTemplate.ModbusTLSId, role, keyUsages, extendedKeyUsages),
                                               null,
                                               $"Modbus/TLS {role} (EnrollCertificate {Ask.RequestId})",
                                               out var request,
                                               out var error,
                                               out var notSaved))
            {
                return CertificateEnrollmentResult.Reject(notSaved ? "InternalError" : CertificateEnrollment.InvalidExtension,
                                                          $"No key could be made for '{subject}': {error}");
            }

            if (!KeepWaiting(Ask, target, request.Id))
            {
                Certificates.TryRemoveRequest(request.Id, out _, out _);
                return TooMany();
            }

            SendLater(Ask, () => SendSigningRequest(Ask, request.CSR));

            Log.Notice($"The CSMS had this station make the key {request.Id} of a Modbus/TLS client certificate with the role {role} by EnrollCertificate {Ask.RequestId}" +
                       (evses.Count > 0 ? $": the meters of EVSE {String.Join(", ", evses)} take it to {use} once it comes." : "."),
                       "ocpp", "certificates", "modbus", "security");

            return CertificateEnrollmentResult.Accept(request.Id);

        }

        #endregion

        #region (private) EnrollSSHKey(Ask)

        /// <summary>
        /// A new SSH key of the purpose Station, shown to the CSMS in SignSSHKey
        /// with the request id, as OCPP over SSH section 10.3 rotates a key.
        /// </summary>
        private CertificateEnrollmentResult EnrollSSHKey(CertificateEnrollmentAsk Ask)
        {

            if (Ask.Version != OCPPVersion.OCPP2_1)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.UnknownCertificateType,
                                                          "This station shows its SSH keys in SignSSHKey of OCPP 2.1 only.");

            var purposeText = Ask.Extension(CertificateEnrollment.SSH)?.Text("purpose") ?? "Station";

            if (purposeText == "NTS")
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          "The key this station signs in with at its time servers is the node's, and is not enrolled this way.");

            if (purposeText != "Station" ||
                OCPPConnecting.KeyOf(OCPPv2_1.SSHKeyPurpose.Station) is null)
            {
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"'{purposeText}' is no purpose of a key this station enrolls: Station.");
            }

            if (Ask.KeyAlgorithm is not null and not "ed25519")
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.KeyAlgorithmNotSupported,
                                                          "This station's SSH keys are Ed25519 keys: ed25519.");

            var target = "ssh:Station";

            if (!KeepWaiting(Ask, target, target))
                return TooMany();

            SendLater(Ask, async () => {

                var response = await OCPPConnecting.RotateSSHKey(OCPPv2_1.SSHKeyPurpose.Station,
                                                                 $"its CSMS asked for it by EnrollCertificate {Ask.RequestId}",
                                                                 Ask.RequestId);

                return response is null
                           ? "no key could be made or shown"
                           : response.Status != OCPPv2_1.GenericStatus.Accepted
                                 ? OCPPv2_1.GenericStatusExtensions.AsText(response.Status)
                                 : null;

            });

            return CertificateEnrollmentResult.Accept(target);

        }

        #endregion


        #region (private) EnrollFileServerSSHKey(Ask)

        /// <summary>
        /// A new key of one login at one of this station's file servers - a
        /// LogUploadSSHKey or a FirmwareDownloadSSHKey (section 5.2): made at
        /// once, shown in SignSSHKey with the peer, the login and the request
        /// id, and used once SSHKeySigned confirms it under that request id. A
        /// key that is in use stays in use until then, and is offered second
        /// afterwards until a transfer has worked with the new one ("SFTP for
        /// Logfile Uploads and Firmware Downloads", section 9.3).
        /// </summary>
        /// <remarks>
        /// A file server is allowed uploads and downloads, not logs or firmware:
        /// where one login serves both, the two types name the same key, and
        /// either rotates it. The type says only which way the key is for, and
        /// a file server that is not used that way is refused.
        /// </remarks>
        private CertificateEnrollmentResult EnrollFileServerSSHKey(CertificateEnrollmentAsk Ask)
        {

            if (Ask.Version != OCPPVersion.OCPP2_1)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.UnknownCertificateType,
                                                          "This station shows its SSH keys in SignSSHKey of OCPP 2.1 only.");

            if (Ask.Extension(CertificateEnrollment.FileServer) is not EnrollmentExtension fileServer ||
                fileServer.Text("peer")  is not String peer  ||
                fileServer.Text("login") is not String loginText)
            {
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"A {Ask.CertificateType} names the file server and the login in the extension '{CertificateEnrollment.FileServer}': peer and login.");
            }

            if (FileServers.FirstOrDefault(server => String.Equals(server.Id, peer, StringComparison.OrdinalIgnoreCase)) is not SSHFileServer server)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"'{peer}' is no file server of this station: an SSH peer whose FileTransfers are set.");

            if (User_Id.TryParse(loginText) is not User_Id login || !FileTransferLogins(server.Id).Contains(login))
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"'{loginText}' is no login of the file server '{server.Id}': {String.Join(", ", FileTransferLogins(server.Id))}.");

            var (direction, way) = Ask.CertificateType == CertificateEnrollment.LogUploadSSHKey
                                       ? (FileTransferDirections.Upload,   "uploads")
                                       : (FileTransferDirections.Download, "downloads");

            if (!server.FileTransfers.Allows(direction))
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"The file server '{server.Id}' is not used for {way}, which a {Ask.CertificateType} is for.");

            if (Ask.KeyAlgorithm is not null and not "ed25519")
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.KeyAlgorithmNotSupported,
                                                          "This station's SSH keys are Ed25519 keys: ed25519.");

            var target = $"sftp:{server.Id}:{login}";

            if (!KeepWaiting(Ask, target, target))
                return TooMany();

            if (RotateFileTransferKey(server.Id, login, out var error) is null)
            {
                OCPPConnecting.Enrollments.TryTake(Ask.RequestId, out _);
                return CertificateEnrollmentResult.Reject("InternalError", error ?? "No key could be made.");
            }

            SendLater(Ask, async () => {

                var response = await OCPPConnecting.ShowFileTransferKey(server.Id,
                                                                        login,
                                                                        $"its CSMS asked for it by EnrollCertificate {Ask.RequestId}",
                                                                        Ask.RequestId);

                return response is null
                           ? "the key could not be shown"
                           : response.Status != OCPPv2_1.GenericStatus.Accepted
                                 ? OCPPv2_1.GenericStatusExtensions.AsText(response.Status)
                                 : null;

            });

            return CertificateEnrollmentResult.Accept(target);

        }

        #endregion


        #region (private) EnrollFileServerClientCertificate(Ask)

        /// <summary>
        /// A TLS client certificate for this station's uploads of logs, or its
        /// downloads of firmware - a LogUploadClientCertificate or a
        /// FirmwareDownloadClientCertificate (section 6.3): shown to an https
        /// file server that asks for one, to every one or to the hosts of the
        /// extension "file-server", once its certificate comes. The one it
        /// replaces is kept, and tried once more where the new one is refused,
        /// until a transfer has worked with the new one.
        /// </summary>
        /// <remarks>
        /// ftps:// is not spoken by this station: the certificate is shown over
        /// https:// only.
        /// </remarks>
        private CertificateEnrollmentResult EnrollFileServerClientCertificate(CertificateEnrollmentAsk Ask)
        {

            var direction = Ask.CertificateType == CertificateEnrollment.LogUploadClientCertificate
                                ? FileTransferDirections.Upload
                                : FileTransferDirections.Download;

            var hosts     = Ask.Extension(CertificateEnrollment.FileServer) is EnrollmentExtension fileServer &&
                            fileServer.Properties["hosts"] is not null
                                ? fileServer.Texts("hosts")
                                : [];

            if (hosts is null || hosts.Any(host => host.Length == 0 || host.Length > 255 || host.Any(Char.IsWhiteSpace)))
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          "The hosts of the extension 'file-server' are an array of host names.");

            if (!TryAlgorithm(Ask, out var algorithm, out var refused) ||
                !TryKeyUsages(Ask, out var keyUsages, out var extendedKeyUsages, out refused))
                return refused!;

            var before = Certificates.Get(FileTransferClientCertificateOf(direction)?.Identity, CertificateKind.TLSIdentity);

            if (Ask.Replaces is CertificateHash hash)
            {

                if (IdentityOf(hash, CertificateKind.TLSIdentity) is not CertificateEntry replaced)
                    return CertificateEnrollmentResult.Reject(CertificateEnrollment.UnknownCertificate,
                                                              $"This station has no TLS identity of serial number {hash.SerialNumber}.");

                before = replaced;

            }

            var target  = $"filetransfer:{(direction == FileTransferDirections.Upload ? "upload" : "download")}";

            if (!OCPPConnecting.Enrollments.CanTake(Ask.CertificateType, target))
                return TooMany();

            var subject = WithMoreOf(before?.Subject ?? cs02.Id.ToString(), Ask.Subject);

            if (!Certificates.TryCreateRequest(CertificateKind.TLSIdentity,
                                               subject,
                                               algorithm ?? KeyAlgorithmOf(before),
                                               new CertificateRequestAsks(null, null, keyUsages, extendedKeyUsages),
                                               null,
                                               $"{Ask.CertificateType} (EnrollCertificate {Ask.RequestId})",
                                               out var request,
                                               out var error,
                                               out var notSaved))
            {
                return CertificateEnrollmentResult.Reject(notSaved ? "InternalError" : CertificateEnrollment.InvalidExtension,
                                                          $"No key could be made for '{subject}': {error}");
            }

            if (!KeepWaiting(Ask, target, request.Id))
            {
                Certificates.TryRemoveRequest(request.Id, out _, out _);
                return TooMany();
            }

            SendLater(Ask, () => SendSigningRequest(Ask, request.CSR));

            Log.Notice($"The CSMS had this station make the key {request.Id} of the client certificate of its {(direction == FileTransferDirections.Upload ? "uploads" : "downloads")} by EnrollCertificate {Ask.RequestId}: " +
                       $"https file servers that ask for one are shown it once it comes{(hosts.Count > 0 ? $" - {String.Join(", ", hosts)} only" : "")}.",
                       "ocpp", "certificates", "filetransfer", "security");

            return CertificateEnrollmentResult.Accept(request.Id);

        }

        #endregion


        #region (private) EnrollServerCertificate(Ask)

        /// <summary>
        /// A server certificate for one of this station's listeners - its OCPP
        /// server door, or its pages over HTTPS (section 6.2): a new server key
        /// beside the keys the listener has, with no start until its certificate
        /// has come, and then the start and the end of the extension "server".
        /// Nothing else is switched, ended or taken out.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The key is made at once, in a carrier certificate, so that its key
        /// pin is among those of the listener from the start; it is presented
        /// only once its certificate is here, from its start on, where it is the
        /// newest key valid then (Key Pins Specification 0.2, section 9; Achim,
        /// 2026-12-07). A listener with no key valid would otherwise present
        /// the carrier, which a client that checks names against its roots
        /// refuses.
        /// </para>
        /// <para>
        /// One listener per request: a server key belongs to one listener, and
        /// one EnrollCertificate makes one key. A CSMS that wants the same names
        /// on both asks twice.
        /// </para>
        /// </remarks>
        private CertificateEnrollmentResult EnrollServerCertificate(CertificateEnrollmentAsk Ask)
        {

            if (Ask.Extension(CertificateEnrollment.Server) is not EnrollmentExtension server)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"A ServerCertificate names the listener that shows it in the extension '{CertificateEnrollment.Server}': ocpp or https.");

            if (server.Texts("listeners") is not IReadOnlyList<String> listeners || listeners.Count != 1)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          "This station takes one listener per ServerCertificate - ocpp or https: a server key belongs to one listener.");

            if (ListenerOf(listeners[0]) is not (String listener, UInt16 port))
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"This station has no listener '{listeners[0]}': ocpp (its OCPP server door{(StationPort is null ? ", which is not open" : "")}) or https (its pages).");

            if (server.Properties["ports"] is not null)
            {

                if (server.Integers("ports") is not IReadOnlyList<Int64> ports)
                    return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                              "The ports of a ServerCertificate are an array of numbers.");

                if (ports.Any(one => one != port))
                    return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                              $"The listener '{listeners[0]}' of this station has the one port {port}.");

            }

            if (!TryWindowOf(Ask, out var validFrom, out var validUntil, out var refused) ||
                !TryAlgorithm(Ask, out var algorithm, out refused) ||
                !TryKeyUsages(Ask, out var keyUsages, out var extendedKeyUsages, out refused))
                return refused!;

            var names = (Ask.SubjectAltNames?.DNSNames ?? []).Concat(Ask.SubjectAltNames?.IPAddresses ?? []).ToArray();

            if (names.Length == 0)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          "A ServerCertificate names what the server is reachable as in subjectAltNames: a client checks the name it dialled against them.");

            if (Ask.Replaces is CertificateHash hash)
            {

                if (IdentityOf(hash, CertificateKind.TLSServerIdentity) is not CertificateEntry replaced)
                    return CertificateEnrollmentResult.Reject(CertificateEnrollment.UnknownCertificate,
                                                              $"This station has no TLS server identity of serial number {hash.SerialNumber}.");

                // A server key is not replaced (section 6.2): the one named
                // only says what kind of key the new one is.
                algorithm ??= KeyAlgorithmOf(replaced);

            }

            var target = $"server:{listener}";

            if (!OCPPConnecting.Enrollments.CanTake(Ask.CertificateType, target))
                return TooMany();

            var subject = Ask.Subject is CertificateSubject asked && !asked.IsEmpty
                              ? DistinguishedName(asked)
                              : names[0];

            if (!Certificates.TryCreateServerKey(listener, algorithm, ServerKey.NoStartYet, null, out var key, out var error, out var notSaved))
                return CertificateEnrollmentResult.Reject(notSaved ? "InternalError" : CertificateEnrollment.KeyAlgorithmNotSupported,
                                                          $"No key could be made for the listener '{listeners[0]}': {error}");

            if (!Certificates.TryCreateServerKeyRequest(key.KeyPin,
                                                        subject,
                                                        new CertificateRequestAsks(null, null, keyUsages, extendedKeyUsages, names),
                                                        out var request,
                                                        out error))
            {
                Certificates.Remove(key.CarrierId, out _);
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"No signing request could be made for '{subject}': {error}");
            }

            if (!KeepWaiting(Ask, target, key.Id))
            {
                Certificates.Remove(key.CarrierId, out _);
                return TooMany();
            }

            SendLater(Ask, () => SendSigningRequest(Ask, request.CSR));

            Log.Notice($"The CSMS had this station make the server key '{key.Id}' with the key pin {key.KeyPin.ToHex()} for the listener '{listeners[0]}' by EnrollCertificate {Ask.RequestId}, " +
                       $"for {String.Join(", ", names)}: it is presented once its certificate has come, {WindowText(validFrom, validUntil)}.",
                       "ocpp", "certificates", "tls", "security");

            return CertificateEnrollmentResult.Accept(key.Id);

        }

        /// <summary>
        /// The listener of this station a name of the extension "server" means,
        /// and its port - or null where it has none of that name.
        /// </summary>
        private (String Listener, UInt16 Port)? ListenerOf(String Name)

            => Name switch {
                   "ocpp"   => StationPort is OCPPStationServer door
                                   ? (StationListener, (door.Settings.TCPPort ?? door.Setup.DefaultTCPPort).ToUInt16())
                                   : null,
                   "https"  => (WebServerCertificate.Listener, HTTPPort.ToUInt16()),
                   _        => null
               };

        /// <summary>
        /// The start and the end of a ServerCertificate, as its extension
        /// "server" gives them - each null where it gives none.
        /// </summary>
        private Boolean TryWindowOf(CertificateEnrollmentAsk          Ask,
                                    out DateTimeOffset?               ValidFrom,
                                    out DateTimeOffset?               ValidUntil,
                                    out CertificateEnrollmentResult?  Refused)
        {

            ValidFrom   = null;
            ValidUntil  = null;
            Refused     = null;

            var server = Ask.Extension(CertificateEnrollment.Server);

            foreach (var (name, isStart) in new[] { ("validFrom", true), ("validUntil", false) })
            {

                if (server?.Properties[name] is not JToken token || token.Type == JTokenType.Null)
                    continue;

                if (ServerKeyMoment(token) is not DateTimeOffset moment)
                {
                    Refused = CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                                 $"'{token}' is no {name}: a date and a time in RFC 3339, such as 2027-01-01T00:00:00Z.");
                    return false;
                }

                if (isStart) ValidFrom  = moment;
                else         ValidUntil = moment;

            }

            if (!ServerKey.TryCheckWindow(ValidFrom, ValidUntil, TimeProvider.GetUtcNow(), out var error))
            {
                Refused = CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension, error);
                return false;
            }

            return true;

        }

        private static DateTimeOffset? ServerKeyMoment(JToken Token)

            => Token.Type == JTokenType.Date
                   ? Token.ToObject<DateTimeOffset>()
                   : Token.Type == JTokenType.String &&
                     Token.Value<String>() is String text &&
                     text.Contains('T', StringComparison.OrdinalIgnoreCase) &&
                     DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                       ? parsed
                       : null;

        private static String WindowText(DateTimeOffset? ValidFrom, DateTimeOffset? ValidUntil)

            => (ValidFrom  is DateTimeOffset from  ? $"from {from:o}"   : "from then") +
               (ValidUntil is DateTimeOffset until ? $" until {until:o}" : ", with no end");

        #endregion

        #region (private) ServerCertificateCame(Pending, Identity)

        /// <summary>
        /// The certificate of an enrolled server key is here: the key takes the
        /// start and the end the CSMS asked for, and is presented from its start
        /// on where it is the newest key valid then.
        /// </summary>
        private void ServerCertificateCame(PendingEnrollment  Pending,
                                           CertificateEntry?  Identity)
        {

            var key = Certificates.ServerKeys(Pending.Target["server:".Length..]).
                                   FirstOrDefault(one => one.Id == Pending.KeyId);

            if (key is null)
            {
                Log.Warning($"The server key '{Pending.KeyId}' of EnrollCertificate {Pending.RequestId} is gone: its certificate is kept, and presented by nothing.",
                            "ocpp", "certificates", "tls", "security");
                return;
            }

            TryWindowOf(Pending.Ask, out var validFrom, out var validUntil, out _);

            if (!Certificates.TrySetServerKeyWindow(key.KeyPin, true, validFrom, true, validUntil, out var changed, out _, out var error))
            {
                Log.Warning($"The server key '{key.Id}' of EnrollCertificate {Pending.RequestId} has its certificate, and could not be given its start and end: {error} It waits with no start.",
                            "ocpp", "certificates", "tls", "security");
                return;
            }

            var presented = Certificates.PresentedServerKey(key.Listener)?.KeyPin == key.KeyPin;

            Log.Notice($"The server key '{key.Id}' of EnrollCertificate {Pending.RequestId} has its certificate{(Identity is not null ? $" '{Identity.Id}'" : "")} " +
                       $"and is valid {CertificateStore.WindowText(changed)}" +
                       (presented ? $": the listener '{key.Listener}' presents it from the next handshake on." : "."),
                       "ocpp", "certificates", "tls", "security");

        }

        #endregion

        #region (private) ForgetEnrolledKey(Pending)

        /// <summary>
        /// Let go of the key of an enrollment that gets no certificate: its
        /// signing request, or the server key that waits with no start.
        /// </summary>
        private void ForgetEnrolledKey(PendingEnrollment Pending)
        {

            if (CertificateEnrollment.IsSSHKey(Pending.CertificateType))
                return;

            if (Pending.CertificateType == CertificateEnrollment.ServerCertificate)
            {

                var key = Certificates.ServerKeys(Pending.Target["server:".Length..]).
                                       FirstOrDefault(one => one.Id == Pending.KeyId && one.HasNoStartYet);

                if (key is not null)
                    Certificates.Remove(key.CarrierId, out _);

                return;

            }

            pendingStationCertificates.TryRemove(Pending.KeyId, out _);
            Certificates.TryRemoveRequest(Pending.KeyId, out _, out _);

        }

        #endregion


        #region (private) AttachEnrollment(ChargePoint)

        /// <summary>
        /// CertificateSigned of OCPP 1.6 with the request id of a key a central
        /// system had this station make by EnrollCertificate (section 7.1): the
        /// node of OCPP 1.6 takes no certificate of its own. The one handler of
        /// CertificateSigned the node has: the station key's certificate is
        /// taken here too, asked first.
        /// </summary>
        private void AttachEnrollment(OCPPv1_6.TestChargePointNode ChargePoint)
        {

            ChargePoint.OCPP.IN.OnCertificateSigned += (timestamp, sender, connection, request, cancellationToken) => {

                OCPPv1_6.CP.CertificateSignedResponse Rejected(String Why)
                {
                    Log.Warning($"A CertificateSigned of OCPP 1.6 was rejected: {Why}", "ocpp", "certificates", "security");
                    return new OCPPv1_6.CP.CertificateSignedResponse(request, OCPPv1_6.CertificateSignedStatus.Rejected);
                }

                var isEnrolled = request.SignCertificateRequestId is Int32 requestId &&
                                 OCPPConnecting.Enrollments.TryGet(requestId, out _);

                // The station key's - see ChargingStation.StationKey.cs: of its
                // type, or of none and for no enrolled key.
                if (StationKeyCertificateSigned(request, isEnrolled) is OCPPv1_6.CP.CertificateSignedResponse stationKey)
                    return Task.FromResult(stationKey);

                if (request.SignCertificateRequestId is not Int32 enrolled ||
                    !OCPPConnecting.Enrollments.TryGet(enrolled, out var pending))
                    return Task.FromResult(Rejected("no key of this station waits under its request id."));

                if (request.CertificateType is String type && type != pending.CertificateType)
                    return Task.FromResult(Rejected($"the request {pending.RequestId} waits for a {pending.CertificateType}, not for a {type}."));

                var (accepted, reasonCode, why) = TakeEnrolledCertificate(request.CertificateChain.Select(certificate => certificate.Parsed), pending);

                return Task.FromResult(
                           accepted
                               ? new OCPPv1_6.CP.CertificateSignedResponse(request, OCPPv1_6.CertificateSignedStatus.Accepted)
                               : Rejected($"{reasonCode}: {why}")
                       );

            };

        }

        #endregion

        #region (private) EnrolledCertificateSigned(Request, Pending, CancellationToken)

        /// <summary>
        /// CertificateSigned brings the certificate of a key a CSMS had this station
        /// make, other than its own: taken where it is for that key and carries what
        /// was asked for, and put to use.
        /// </summary>
        private OCPPv2_1.CS.CertificateSignedResponse EnrolledCertificateSigned(OCPPv2_1.CSMS.CertificateSignedRequest  Request,
                                                                                 PendingEnrollment                       Pending)
        {

            OCPPv2_1.CS.CertificateSignedResponse Rejected(String ReasonCode, String Why)
            {
                Log.Warning($"A CertificateSigned for EnrollCertificate {Pending.RequestId} was rejected ({ReasonCode}): {Why}", "ocpp", "certificates", "security");
                return new OCPPv2_1.CS.CertificateSignedResponse(Request,
                                                                 OCPPv2_1.CertificateSignedStatus.Rejected,
                                                                 new OCPPv2_1.StatusInfo(ReasonCode, Why.Length > 1024 ? Why[..1024] : Why));
            }

            if (Request.CertificateType is OCPPv2_1.CertificateSigningUse type && type.ToString() != Pending.CertificateType)
                return Rejected(CertificateEnrollment.UnknownRequest,
                                $"The request {Pending.RequestId} waits for a {Pending.CertificateType}, not for a {type}.");

            var (accepted, reasonCode, why) = TakeEnrolledCertificate(Request.CertificateChain.Select(certificate => certificate.Parsed), Pending);

            return accepted
                       ? new OCPPv2_1.CS.CertificateSignedResponse(Request, OCPPv2_1.CertificateSignedStatus.Accepted)
                       : Rejected(reasonCode!, why!);

        }

        #endregion

        #region (private) TakeEnrolledCertificate(Chain, Pending)

        /// <summary>
        /// What both versions share of a certificate of an enrolled key.
        /// </summary>
        private (Boolean Accepted, String? ReasonCode, String? Why) TakeEnrolledCertificate(IEnumerable<X509Certificate2?>  Chain,
                                                                                            PendingEnrollment               Pending)
        {

            var chain = Chain.ToArray();

            if (chain.Length == 0 || chain.Any(certificate => certificate is null))
                return (false, "InvalidCertificate", "The certificate chain holds something that is no PEM encoded X.509 certificate.");

            var leaf = chain[0]!;

            if (Pending.CertificateType == CertificateEnrollment.ModbusTLSClientCertificate &&
                Pending.Ask.Extension(CertificateEnrollment.ModbusTLS)?.Text("role") is String asked)
            {

                var role = RoleExtractor.TryExtractRole(leaf);

                if (role != asked && role != asked + "SunSpec")
                    return (false, CertificateEnrollment.MissingExtension,
                            $"The certificate carries {(role is null ? "no SunSpec role" : $"the SunSpec role {role}")}, and the role {asked} was asked for.");

            }

            var isServer = Pending.CertificateType == CertificateEnrollment.ServerCertificate;

            var forFileTransfers = Pending.CertificateType is CertificateEnrollment.LogUploadClientCertificate or CertificateEnrollment.FirmwareDownloadClientCertificate;

            if (forFileTransfers &&
                leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault() is X509EnhancedKeyUsageExtension usages &&
                !usages.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.2"))
            {
                return (false, CertificateEnrollment.MissingExtension,
                        $"The certificate does not say it is a TLS client's (clientAuth), and a {Pending.CertificateType} was asked for.");
            }

            if (isServer)
            {

                if (!leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(usage => usage.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.1")))
                    return (false, CertificateEnrollment.MissingExtension,
                            "The certificate does not say it is a TLS server's (serverAuth), and a ServerCertificate was asked for.");

                var leafKeyId = KeyPin.FromSubjectPublicKeyInfo(leaf.PublicKey.ExportSubjectPublicKeyInfo()).ToHex()[..CertificateEntry.IdLength];

                if (leafKeyId != Pending.KeyId)
                    return (false, "InvalidCertificate",
                            $"The certificate is not that of the server key {Pending.KeyId} the request {Pending.RequestId} waits with.");

            }

            if (!Certificates.TryAnswerRequest(String.Join("\n", chain.Select(certificate => certificate!.ExportCertificatePem())),
                                               out var identity,
                                               out var keyId,
                                               out var warnings,
                                               out var error,
                                               out var notSaved))
            {
                return (false, notSaved ? "InternalError" : "InvalidCertificate", error);
            }

            // A server key's certificate renews its carrier, and answers no request.
            if (!isServer && keyId != Pending.KeyId)
                return (false, "InvalidCertificate",
                        $"The certificate is not that of the key {Pending.KeyId} the request {Pending.RequestId} waits with" +
                        (keyId is not null ? $", but of the key {keyId}, which keeps it." : "."));

            OCPPConnecting.Enrollments.Remove(Pending);

            if (isServer)
                ServerCertificateCame(Pending, identity);

            if (identity is null)
            {
                Log.Warning($"CertificateSigned brought the certificate of the key {keyId} enrolled by EnrollCertificate {Pending.RequestId}, which this station cannot show: {String.Join(" ", warnings)}",
                            "ocpp", "certificates", "security");
                return (true, null, null);
            }

            Log.Notice($"CertificateSigned brought the certificate of the key {keyId} enrolled by EnrollCertificate {Pending.RequestId}: the identity '{identity.Id}'" +
                       (warnings.Count > 0 ? $" ({String.Join(" ", warnings)})" : "") + ".",
                       "ocpp", "certificates", "security");

            if (forFileTransfers)
            {

                var direction = Pending.CertificateType == CertificateEnrollment.LogUploadClientCertificate
                                    ? FileTransferDirections.Upload
                                    : FileTransferDirections.Download;

                var hosts     = Pending.Ask.Extension(CertificateEnrollment.FileServer)?.Texts("hosts") ?? [];

                if (!TrySetFileTransferClientCertificate(direction, identity.Id, hosts, out var notShown))
                    Log.Warning($"The identity '{identity.Id}' enrolled by EnrollCertificate {Pending.RequestId} is not shown to file servers: {notShown}",
                                "ocpp", "certificates", "filetransfer", "security");

            }

            if (Pending.CertificateType == CertificateEnrollment.ModbusTLSClientCertificate)
            {
                var shown = identity.Id;
                var from  = identity.NotBefore;
                _ = Task.Run(() => MetersTake(Pending, shown, from), CancellationToken.None);
            }

            return (true, null, null);

        }

        #endregion

        #region (private) MetersTake(Pending, IdentityId, NotBefore)

        /// <summary>
        /// The meters of the EVSEs of a ModbusTLSClientCertificate take its identity,
        /// once it is valid, to read, to write, or both.
        /// </summary>
        private async Task MetersTake(PendingEnrollment  Pending,
                                      String             IdentityId,
                                      DateTimeOffset     NotBefore)
        {

            var modbus = Pending.Ask.Extension(CertificateEnrollment.ModbusTLS);
            var evses  = modbus?.Integers("evses") ?? [];
            var use    = modbus?.Text("use") ?? "read";

            if (evses.Count == 0)
                return;

            var wait = NotBefore - TimeProvider.GetUtcNow();

            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, TimeProvider);

            var values = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);

            if (use is "read"  or "both") values["ReadIdentity"]  = IdentityId;
            if (use is "write" or "both") values["WriteIdentity"] = IdentityId;

            var origin = protocols.WWCP.Node.ChangeOrigin.OCPP("CSMS");

            foreach (var number in evses)
            {

                var evse = (Byte) number;

                if (!TrySetMeterVariables(evse, values, out var changed, out _, out _, out var error) || changed is null)
                {
                    Log.Warning($"The meter of EVSE {evse} could not take the identity '{IdentityId}' enrolled by EnrollCertificate {Pending.RequestId}: {error}",
                                "ocpp", "certificates", "modbus", "security");
                    continue;
                }

                var (success, notTaken, _) = await UpdateMeterConfiguration(changed.ToCompleteJSON(), CancellationToken.None, origin);

                if (success)
                    Log.Notice($"The meter of EVSE {evse} {(use == "both" ? "reads and writes" : use + "s")} as '{IdentityId}', enrolled by EnrollCertificate {Pending.RequestId}.",
                               "ocpp", "certificates", "modbus", "security");
                else
                    Log.Warning($"The meter of EVSE {evse} could not take the identity '{IdentityId}' enrolled by EnrollCertificate {Pending.RequestId}: {notTaken}",
                                "ocpp", "certificates", "modbus", "security");

            }

        }

        #endregion


        #region (private) SendSigningRequest(Ask, CSR)

        /// <summary>
        /// SignCertificate with the request id and the type of the EnrollCertificate,
        /// over the version of OCPP it came over. Null where the CSMS took it,
        /// otherwise what it said.
        /// </summary>
        private async Task<String?> SendSigningRequest(CertificateEnrollmentAsk  Ask,
                                                       String                    CSR)
        {

            if (Ask.Version == OCPPVersion.OCPP1_6)
            {

                if (cs01 is null)
                    return "this station speaks no OCPP 1.6";

                // The central system is known to the node of OCPP 1.6 by the id it
                // registered with, not as "CSMS".
                var registration = PrimaryRegistrationOf(cs01);

                if (registration is null)
                    return "no central system has this station's OCPP 1.6 node registered";

                var response16 = await cs01.OCPP.OUT.SignCertificate(
                                           new OCPPv1_6.CP.SignCertificateRequest(
                                               SourceRouting.To(registration.Destination),
                                               CSR,
                                               RequestId:                 cs01.NextRequestId,
                                               RequestTimestamp:          cs01.Now,
                                               RequestTimeout:            cs01.OCPP.DefaultRequestTimeout,
                                               NetworkPath:               NetworkPath.From(cs01.Id),
                                               SignCertificateRequestId:  Ask.RequestId,
                                               CertificateType:           Ask.CertificateType
                                           )
                                       );

                return response16.Status == OCPPv1_6.GenericStatus.Accepted
                           ? null
                           : $"{response16.Status}{(response16.Result is not null ? $" ({response16.Result})" : "")}";

            }

            var response = await cs02.OCPP.OUT.SignCertificate(
                                     new OCPPv2_1.CS.SignCertificateRequest(
                                         SourceRouting.To(NetworkingNode_Id.CSMS),
                                         Ask.RequestId,
                                         CSR,
                                         OCPPv2_1.CertificateSigningUse.Parse(Ask.CertificateType)
                                     )
                                 );

            return response.Status == OCPPv2_1.GenericStatus.Accepted
                       ? null
                       : $"{OCPPv2_1.GenericStatusExtensions.AsText(response.Status)}{(response.StatusInfo is not null ? $" ({response.StatusInfo.ReasonCode})" : "")}";

        }

        #endregion

        #region (private) SendLater(Ask, Send)

        /// <summary>
        /// Send the signing request of an enrolled key a moment after the answer
        /// went out - and let go of the key where the CSMS does not take it.
        /// </summary>
        private void SendLater(CertificateEnrollmentAsk  Ask,
                               Func<Task<String?>>       Send)
        {

            _ = Task.Run(async () => {

                    await Task.Delay(SigningRequestFollowsAfter, TimeProvider);

                    String? said;

                    try
                    {
                        said = await Send();
                    }
                    catch (Exception e)
                    {
                        said = e.Message;
                    }

                    if (said is null)
                        return;

                    if (OCPPConnecting.Enrollments.TryTake(Ask.RequestId, out var pending))
                        ForgetEnrolledKey(pending);

                    Log.Warning($"The signing request of the {Ask.CertificateType} of EnrollCertificate {Ask.RequestId} was not taken: {said}. The key made for it is gone again.",
                                "ocpp", "certificates", "security");

                }, CancellationToken.None);

        }

        #endregion

        #region (private) KeepWaiting(Ask, Target, KeyId) / TooMany() / LetGoOfExpiredEnrollments()

        /// <summary>
        /// Keep the key waiting for its certificate - in place of one that waits for
        /// the same - and let go of what is no longer waited for.
        /// </summary>
        private Boolean KeepWaiting(CertificateEnrollmentAsk  Ask,
                                    String                    Target,
                                    String                    KeyId)
        {

            if (!OCPPConnecting.Enrollments.TryAdd(new PendingEnrollment(Ask.RequestId,
                                                                         Ask.CertificateType,
                                                                         Target,
                                                                         KeyId,
                                                                         Ask,
                                                                         TimeProvider.GetUtcNow()),
                                                   out var replaced,
                                                   out var expired))
            {
                return false;
            }

            foreach (var gone in expired.Append(replaced).OfType<PendingEnrollment>())
                LetGoOf(gone);

            return true;

        }

        private static CertificateEnrollmentResult TooMany()

            => CertificateEnrollmentResult.Reject(CertificateEnrollment.TooManyPendingRequests,
                                                  $"This station keeps {CertificateEnrollment.MaxPendingEnrollments} keys waiting for their certificates already.");

        private void LetGoOfExpiredEnrollments()
        {
            foreach (var gone in OCPPConnecting.Enrollments.Expire())
                LetGoOf(gone);
        }

        private void LetGoOf(PendingEnrollment Gone)
        {

            ForgetEnrolledKey(Gone);

            Log.Info($"The key {Gone.KeyId} of EnrollCertificate {Gone.RequestId} no longer waits for its certificate.", "ocpp", "certificates", "security");

        }

        #endregion

        #region (private) TryAlgorithm(Ask, ...) / TryKeyUsages(Ask, ...)

        private static Boolean TryAlgorithm(CertificateEnrollmentAsk          Ask,
                                            out String?                       Algorithm,
                                            out CertificateEnrollmentResult?  Refused)
        {

            Algorithm  = null;
            Refused    = null;

            if (Ask.KeyAlgorithm is null)
                return true;

            if (KeyAlgorithm.Find(Ask.KeyAlgorithm) is not KeyAlgorithm found)
            {
                Refused = CertificateEnrollmentResult.Reject(CertificateEnrollment.KeyAlgorithmNotSupported,
                                                             $"This station makes no key '{Ask.KeyAlgorithm}': {String.Join(", ", KeyAlgorithm.All.Select(one => one.Id))}.");
                return false;
            }

            Algorithm = found.Id;
            return true;

        }

        private static Boolean TryKeyUsages(CertificateEnrollmentAsk          Ask,
                                            out IReadOnlyList<String>?        KeyUsages,
                                            out IReadOnlyList<String>?        ExtendedKeyUsages,
                                            out CertificateEnrollmentResult?  Refused)
        {

            KeyUsages          = null;
            ExtendedKeyUsages  = null;
            Refused            = null;

            if (Ask.Extension(CertificateEnrollment.KeyUsage) is not EnrollmentExtension usage)
                return true;

            KeyUsages          = usage.Texts("keyUsages");
            ExtendedKeyUsages  = usage.Texts("extendedKeyUsages");

            if (KeyUsages is null || ExtendedKeyUsages is null)
            {
                Refused = CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                             "The key usages and extended key usages are arrays of texts.");
                return false;
            }

            return true;

        }

        #endregion

        #region (private) IdentityOf(Hash, Kind)

        /// <summary>
        /// The identity of the given kind a certificate hash names: by its serial
        /// number, which is unique per issuer, and the hash of its issuer's name.
        /// </summary>
        private CertificateEntry? IdentityOf(CertificateHash  Hash,
                                             CertificateKind  Kind)
        {

            static String Plain(String Hex)
                => Hex.Replace(":", "").TrimStart('0').ToUpperInvariant();

            return Certificates.ByKind(Kind).
                                FirstOrDefault(entry => Plain(entry.SerialNumber) == Plain(Hash.SerialNumber));

        }

        #endregion

        #region (private static) DistinguishedName(Subject) / WithMoreOf(Subject, Asked)

        /// <summary>
        /// The distinguished name of the given attributes, as the store reads one.
        /// </summary>
        private static String DistinguishedName(CertificateSubject Subject)

            => String.Join(", ", Parts(Subject));

        /// <summary>
        /// The station's own subject, with what the CSMS may add to it: the
        /// organizational unit, the country and the serial number.
        /// </summary>
        private static String WithMoreOf(String               Own,
                                         CertificateSubject?  Asked)
        {

            var parts = Parts(new CertificateSubject(null, null, Asked?.OrganizationalUnitName, Asked?.CountryName, Asked?.SerialNumber)).ToArray();

            if (parts.Length == 0)
                return Own;

            var own = Own.Contains('=')
                          ? Own
                          : $"CN={Escaped(Own)}";

            return String.Join(", ", parts.Prepend(own));

        }

        private static IEnumerable<String> Parts(CertificateSubject Subject)
        {
            if (Subject.CommonName             is String cn) yield return $"CN={Escaped(cn)}";
            if (Subject.OrganizationalUnitName is String ou) yield return $"OU={Escaped(ou)}";
            if (Subject.OrganizationName       is String o)  yield return $"O={Escaped(o)}";
            if (Subject.CountryName            is String c)  yield return $"C={Escaped(c)}";
            if (Subject.SerialNumber           is String sn) yield return $"SERIALNUMBER={Escaped(sn)}";
        }

        private static String Escaped(String Text)

            => String.Concat(Text.Select(character => character is ',' or '+' or '"' or '\\' or '<' or '>' or ';' or '='
                                                         ? "\\" + character
                                                         : character.ToString()));

        #endregion

    }

}
