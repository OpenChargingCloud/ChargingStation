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

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// What a back end may ask of a charging station over OCPP, and this one
    /// does not do: refused, with the reason.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The OCPP nodes this station is built on answer more than it can do: they
    /// are the ones the tests of the protocol talk to, and say "Accepted" to a
    /// charging profile, a local list or a cable plugged in by remote control.
    /// Said by a charging station, that is a promise: a back end that was told
    /// "Accepted" to a limit relies on the limit, and one that took an EVSE out
    /// of service sends somebody with a screwdriver. So what nothing here follows
    /// is answered NotSupported, the CALLERROR OCPP has for it - for smart
    /// charging the specification asks for that word (use case K01).
    /// </para>
    /// <para>
    /// Asked for after the rights: whoever may not ask is told that, and not what
    /// this station can do. What is implemented one day is taken from the list.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region (static) NotSupported21 / NotSupported16

        private const String NoSmartCharging      = "This charging station has no smart charging: it follows no charging profile, and calculates no schedule.";
        private const String NoBidirectional      = "This charging station does not feed energy back.";
        private const String NoLocalList          = "This charging station keeps no local authorization list.";
        private const String NoCustomerData       = "This charging station does not look for the data of a customer, and removes none.";
        private const String NoPublishedFirmware  = "This charging station publishes no firmware for others.";
        private const String NoRevocationLists    = "This charging station fetches no certificate revocation list.";
        private const String NoRunningCost        = "This charging station shows no running cost a back end calculated.";
        private const String NoFiles              = "This charging station keeps no files for a back end; its log is asked for with GetLog.";
        private const String NoE2ETariffs         = "This charging station takes its tariffs with SetDefaultTariff, and no end-to-end signed ones.";
        private const String NoSimulator          = "This charging station is no simulator: nobody plugs in a cable, swipes a card or moves its clock over OCPP.";

        /// <summary>
        /// What this station does not do of what may be asked over OCPP 2.1, and
        /// why, by its action.
        /// </summary>
        public static readonly IReadOnlyDictionary<String, String> NotSupported21 = new Dictionary<String, String>(StringComparer.Ordinal) {

            { "SetChargingProfile",            NoSmartCharging     },
            { "GetCompositeSchedule",          NoSmartCharging     },
            { "UpdateDynamicSchedule",         NoSmartCharging     },
            { "UsePriorityCharging",           NoSmartCharging     },

            { "NotifyAllowedEnergyTransfer",   NoBidirectional     },
            { "AFRRSignal",                    NoBidirectional     },

            { "SendLocalList",                 NoLocalList         },
            { "CustomerInformation",           NoCustomerData      },
            { "PublishFirmware",               NoPublishedFirmware },
            { "UnpublishFirmware",             NoPublishedFirmware },
            { "NotifyCRL",                     NoRevocationLists   },
            { "CostUpdated",                   NoRunningCost       },

            // Vendor extensions of the nodes.
            { "GetFile",                       NoFiles             },
            { "SendFile",                      NoFiles             },
            { "DeleteFile",                    NoFiles             },
            { "ListDirectory",                 NoFiles             },

            { "SetDefaultE2EChargingTariff",   NoE2ETariffs        },
            { "GetDefaultChargingTariff",      NoE2ETariffs        },
            { "RemoveDefaultChargingTariff",   NoE2ETariffs        },

            { "AdjustTimeScale",               NoSimulator         },
            { "AttachCable",                   NoSimulator         },
            { "GetExecutingEnvironment",       NoSimulator         },
            { "GetPWMValue",                   NoSimulator         },
            { "SetCPVoltage",                  NoSimulator         },
            { "SetErrorState",                 NoSimulator         },
            { "SwipeRFIDCard",                 NoSimulator         },
            { "TimeTravel",                    NoSimulator         }

        };

        /// <summary>
        /// The same of OCPP 1.6. Its node answers what it does not know of smart
        /// charging and of the local list with a refusal of its own.
        /// </summary>
        public static readonly IReadOnlyDictionary<String, String> NotSupported16 = new Dictionary<String, String>(StringComparer.Ordinal) {
            { "AdjustTimeScale",               NoSimulator         },
            { "AttachCable",                   NoSimulator         },
            { "GetExecutingEnvironment",       NoSimulator         },
            { "GetPWMValue",                   NoSimulator         },
            { "SetCPVoltage",                  NoSimulator         },
            { "SetErrorState",                 NoSimulator         },
            { "SwipeRFIDCard",                 NoSimulator         },
            { "TimeTravel",                    NoSimulator         }
        };

        #endregion

        #region (private) AttachWhatIsNotSupported(ChargePoint, ChargingStation)

        /// <summary>
        /// Refuse, at both new OCPP nodes, what this station does not do, and
        /// answer what a node can only guess at: what became of a transaction.
        /// </summary>
        private void AttachWhatIsNotSupported(OCPPv1_6.TestChargePointNode         ChargePoint,
                                              OCPPv2_1.CS.TestChargingStationNode  ChargingStation)
        {

            ChargePoint.    OCPP.IN.NotSupportedHere = (connection, action, payload) => NotSupported16.GetValueOrDefault(action);
            ChargingStation.OCPP.IN.NotSupportedHere = (connection, action, payload) => NotSupported21.GetValueOrDefault(action);

            ChargingStation.OnGetTransactionStatusByOwner = (request, cancellationToken) => {

                var id = request.TransactionId?.ToString();

                return Task.FromResult<OCPPv2_1.CS.GetTransactionStatusResponse?>(
                           new OCPPv2_1.CS.GetTransactionStatusResponse(
                               request,
                               MessagesInQueue:   ocppQueue21.Pending.Any(message => message.Kind == TransactionEventKind &&
                                                                                     (id is null || message.Payload["transaction"]?.ToString() == id)),
                               OngoingIndicator:  id is null
                                                      ? null
                                                      : Transactions.Of(id)?.IsRunning ?? false
                           )
                       );

            };

        }

        #endregion

    }

}
