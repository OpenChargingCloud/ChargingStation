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
                  CertificateEnrollment.FirmwareDownloadClientCertificate,
                  CertificateEnrollment.DNSClientCertificate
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
                  CertificateEnrollment.FileServer,
                  CertificateEnrollment.NameServer
              ];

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
                   CertificateEnrollment.NameServer  => CertificateType == CertificateEnrollment.DNSClientCertificate,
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
                       CertificateEnrollment.ChargingStationCertificate  => Task.FromResult(EnrollItsOwnCertificate (Ask)),
                       CertificateEnrollment.ModbusTLSClientCertificate  => Task.FromResult(EnrollMeterCertificate  (Ask)),
                       CertificateEnrollment.ServerCertificate           => Task.FromResult(EnrollServerCertificate (Ask)),
                       CertificateEnrollment.SSHKey                      => Task.FromResult(EnrollSSHKey            (Ask)),
                       CertificateEnrollment.LogUploadSSHKey             => Task.FromResult(EnrollFileServerSSHKey  (Ask)),
                       CertificateEnrollment.FirmwareDownloadSSHKey      => Task.FromResult(EnrollFileServerSSHKey  (Ask)),
                       CertificateEnrollment.LogUploadClientCertificate        => Task.FromResult(EnrollFileServerClientCertificate(Ask)),
                       CertificateEnrollment.FirmwareDownloadClientCertificate => Task.FromResult(EnrollFileServerClientCertificate(Ask)),
                       CertificateEnrollment.DNSClientCertificate        => Task.FromResult(EnrollNameServerCertificate(Ask)),
                       _                                                 => Refused(CertificateEnrollment.UnknownCertificateType,
                                                                                    $"This station enrolls no {Ask.CertificateType}.")
                   };

        }

        private static Task<CertificateEnrollmentResult> Refused(String ReasonCode, String Why)
            => Task.FromResult(CertificateEnrollmentResult.Reject(ReasonCode, Why));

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

        #region (protected override) ForgetEnrolledKey(Pending)

        /// <summary>
        /// Let go of the key of an enrollment that gets no certificate: its
        /// signing request, or the server key that waits with no start.
        /// </summary>
        protected override void ForgetEnrolledKey(PendingEnrollment Pending)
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

            base.ForgetEnrolledKey(Pending);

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

        #region (protected override) EnrolledCertificateSigned(Request, Pending)

        /// <summary>
        /// CertificateSigned brings the certificate of a key a CSMS had this station
        /// make, other than its own: taken where it is for that key and carries what
        /// was asked for, and put to use.
        /// </summary>
        protected override OCPPv2_1.CS.CertificateSignedResponse EnrolledCertificateSigned(OCPPv2_1.CSMS.CertificateSignedRequest  Request,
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

            var forNameServers   = Pending.CertificateType == CertificateEnrollment.DNSClientCertificate;

            if ((forFileTransfers || forNameServers) && IsNoTLSClients(leaf))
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

            if (forNameServers)
                NameServersTake(Pending, identity);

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

                var (success, notTaken) = await SetMeterVariablesAsync(MeterIdOf(evse), values, origin, CancellationToken.None);

                if (success)
                    Log.Notice($"The meter of EVSE {evse} {(use == "both" ? "reads and writes" : use + "s")} as '{IdentityId}', enrolled by EnrollCertificate {Pending.RequestId}.",
                               "ocpp", "certificates", "modbus", "security");
                else
                    Log.Warning($"The meter of EVSE {evse} could not take the identity '{IdentityId}' enrolled by EnrollCertificate {Pending.RequestId}: {notTaken}",
                                "ocpp", "certificates", "modbus", "security");

            }

        }

        #endregion

    }

}
