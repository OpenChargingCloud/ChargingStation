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

using System.Security.Cryptography.X509Certificates;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A SunSpec meter in the test's own process, speaking Modbus/TLS on a port
    /// the system handed out, with a PKI of its own: a root, a CA that issues
    /// the clients, and a client certificate for every SunSpec role.
    /// </summary>
    internal sealed class MeterOnTheBench : IAsyncDisposable
    {

        private readonly ModbusTlsFrontend        frontend;
        private readonly CancellationTokenSource  stopping;
        private readonly Task                     running;

        private readonly SunSpecMeterDevice?  device;

        /// <summary>
        /// Hermod's simulated meter it serves, where it serves one.
        /// </summary>
        public SunSpecMeterDevice  Device
            => device ?? throw new InvalidOperationException("This bench serves a register image, and no simulated meter.");

        public IPPort              Port    { get; }

        private MeterOnTheBench(SunSpecMeterDevice? Device, ModbusTlsFrontend Frontend, CancellationTokenSource Stopping, Task Running, IPPort Port)
        {
            this.device    = Device;
            this.frontend  = Frontend;
            this.stopping  = Stopping;
            this.running   = Running;
            this.Port      = Port;
        }

        /// <summary>
        /// A meter with the given serial number, its certificates from the PKI
        /// in the given directory, believing the clients of that PKI's root.
        /// </summary>
        public static Task<MeterOnTheBench> Start(String PKI, String SerialNumber)
        {

            // Not simulated: what it measures stays what it measured at its
            // start, so that a test can hold the station to it.
            var device = new SunSpecMeterDevice(SerialNumber, SunSpecMeterMode.ImportOnly, runSimulation: false);

            return Start(PKI, device, new SunSpecBackendFactory(device), new AuthorizationPolicy(device));

        }

        /// <summary>
        /// A device that answers with the registers a test wrote down, to
        /// whoever its PKI's root vouches for.
        /// </summary>
        public static Task<MeterOnTheBench> Serving(String PKI, IModbusBackendFactory Image)

            => Start(PKI, null, Image, new AuthorizationPolicy(new HashSet<UInt16>(), (Image as SigningMeter)?.Commanded ?? new HashSet<UInt16>()));

        private static async Task<MeterOnTheBench> Start(String                 PKI,
                                                         SunSpecMeterDevice?    Device,
                                                         IModbusBackendFactory  Backend,
                                                         AuthorizationPolicy    Policy)
        {

            var server   = ServerCertificateChain.Load(Path.Combine(PKI, "server.chain.crt"), Path.Combine(PKI, "server.key"));
            var root     = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(PKI, "ca.crt"));

            var frontend = new ModbusTlsFrontend(
                               new ModbusTlsFrontendOptions(
                                   System.Net.IPAddress.Loopback, IPPort.Zero,
                                   ServerPfxPath:              null,
                                   ServerPfxPassword:          null,
                                   CaCertPath:                 null,
                                   HandshakeTimeout:           TimeSpan.FromSeconds(5),
                                   IdleTimeout:                TimeSpan.FromMinutes(1),
                                   WriteTimeout:               TimeSpan.FromSeconds(5),
                                   ServerCertificateSelector:  _ => server,
                                   ClientTrustAnchors:         () => [ root ]
                               ),
                               Backend,
                               Policy
                           );

            var stopping = new CancellationTokenSource();
            var running  = Task.Run(() => frontend.RunAsync(stopping.Token));
            var bound    = await frontend.BoundEndPoint;

            return new MeterOnTheBench(Device, frontend, stopping, running, IPPort.Parse((UInt16) bound.Port));

        }

        public async ValueTask DisposeAsync()
        {

            stopping.Cancel();

            try { await running; } catch { }

            frontend.Dispose();
            device?.Dispose();
            stopping.Dispose();

        }

    }

}
