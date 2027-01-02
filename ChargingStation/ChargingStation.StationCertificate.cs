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

using System.Collections.Concurrent;

using cloud.charging.open.protocols.WWCP;
using cloud.charging.open.protocols.WWCP.NetworkingNode;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.PKI;

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.OCPP.Node.Connections;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// The certificate this station shows its CSMS, asked for and brought over
    /// OCPP 2.1 as a ChargingStationCertificate (use cases A02 and A03), and the roots
    /// a CSMS installs for its own servers with InstallCertificate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// How it is asked for, brought, shown and gone back from is what every node does -
    /// see OCPPServingNode.OwnCertificate.cs of WWCP_OCPP_Node. Here is what is a
    /// charging station's own: its certificate type, and the TriggerMessage of
    /// SignChargingStationCertificate.
    /// </para>
    /// <para>
    /// OCPP 2.1 only: the OCPP 1.6 node takes the roots, and asks for no
    /// certificate here. A V2G certificate is refused - this station has no
    /// key of its own a vehicle would be shown.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        private CSMSRootCertificates?  csmsRootCertificates;

        #endregion

        #region Properties

        /// <summary>
        /// A charging station asks for the certificate it shows its CSMS as OCPP 2.1 names it.
        /// </summary>
        protected override OCPPv2_1.CertificateSigningUse? OwnCertificateType
            => OCPPv2_1.CertificateSigningUse.ChargingStationCertificate;

        /// <summary>
        /// The roots for its back ends a CSMS installs, lists and deletes: TLS
        /// roots of this station's certificate store, for "ocpp".
        /// </summary>
        internal CSMSRootCertificates CSMSRootCertificates
            => csmsRootCertificates ??= new CSMSRootCertificates(this);

        #endregion


        #region (internal) AttachStationCertificate(Node)

        /// <summary>
        /// What the OCPP 2.1 node answers of the station's certificate:
        /// CertificateSigned, the trigger of SignChargingStationCertificate,
        /// and the roots of its CSMS.
        /// </summary>
        internal void AttachStationCertificate(OCPPv2_1.CS.TestChargingStationNode Node)
        {

            Node.OnCertificateSignedByOwner  = StationCertificateSigned;
            Node.OnSignCertificateTrigger    = SignCertificateTrigger;

            Node.CertificateSources.Add(CSMSRootCertificates);

        }

        #endregion


        #region (private) SignCertificateTrigger(Request)

        /// <summary>
        /// TriggerMessage of SignChargingStationCertificate: a new key is made,
        /// and shown to the CSMS in SignCertificate. A V2G certificate is the
        /// node's to answer, which has none.
        /// </summary>
        private Task<OCPPv2_1.CS.TriggerMessageResponse?> SignCertificateTrigger(OCPPv2_1.CSMS.TriggerMessageRequest Request)
        {

            // The station key, which signs the challenge to an app (white
            // paper "Charging Tickets", section 10.5) - see ChargingStation.StationKey.cs.
            if (Request.RequestedMessage == OCPPv2_1.MessageTrigger.SignChargingTicketCertificate)
            {

                _ = Task.Run(() => AskForAStationKeyCertificate("its CSMS asked for it"));

                return Task.FromResult<OCPPv2_1.CS.TriggerMessageResponse?>(
                           new OCPPv2_1.CS.TriggerMessageResponse(Request, OCPPv2_1.TriggerMessageStatus.Accepted)
                       );

            }

            if (Request.RequestedMessage != OCPPv2_1.MessageTrigger.SignChargingStationCertificate)
                return Task.FromResult<OCPPv2_1.CS.TriggerMessageResponse?>(
                           new OCPPv2_1.CS.TriggerMessageResponse(Request, OCPPv2_1.TriggerMessageStatus.Rejected,
                                                                  new OCPPv2_1.StatusInfo("NotSupported", "This station has no key of its own a vehicle is shown: it asks for a ChargingStationCertificate and a ChargingTicketCertificate only."))
                       );

            if (!MakesAConnectionToShowACertificateOn)
                return Task.FromResult<OCPPv2_1.CS.TriggerMessageResponse?>(
                           new OCPPv2_1.CS.TriggerMessageResponse(Request, OCPPv2_1.TriggerMessageStatus.Rejected,
                                                                  new OCPPv2_1.StatusInfo("NoTLS", "This station makes no wss:// connection as OCPP 2.1 a certificate could be shown on."))
                       );

            _ = Task.Run(() => AskForItsOwnCertificate("its CSMS asked for it"));

            return Task.FromResult<OCPPv2_1.CS.TriggerMessageResponse?>(
                       new OCPPv2_1.CS.TriggerMessageResponse(Request, OCPPv2_1.TriggerMessageStatus.Accepted)
                   );

        }

        #endregion

        #region (private) StationCertificateSigned(Request, CancellationToken)

        /// <summary>
        /// The CSMS brings a certificate: that of the station key, or of a key every node
        /// keeps.
        /// </summary>
        private Task<OCPPv2_1.CS.CertificateSignedResponse?> StationCertificateSigned(OCPPv2_1.CSMS.CertificateSignedRequest  Request,
                                                                                      CancellationToken                       CancellationToken)

            // The certificate of the station key - see ChargingStation.StationKey.cs -,
            // whatever requestId it carries: asked before an enrolled key's.
            => Request.CertificateType == OCPPv2_1.CertificateSigningUse.ChargingTicketCertificate
                   ? Task.FromResult<OCPPv2_1.CS.CertificateSignedResponse?>(
                         StationKeyCertificateBrought(Request.CertificateChain, "OCPP 2.1", out var reasonCode, out var why)
                             ? new OCPPv2_1.CS.CertificateSignedResponse(Request, OCPPv2_1.CertificateSignedStatus.Accepted)
                             : new OCPPv2_1.CS.CertificateSignedResponse(Request, OCPPv2_1.CertificateSignedStatus.Rejected,
                                                                         new OCPPv2_1.StatusInfo(reasonCode!, why!.Length > 1024 ? why[..1024] : why))
                     )
                   : CertificateSigned(Request, CancellationToken);

        #endregion

    }

}
