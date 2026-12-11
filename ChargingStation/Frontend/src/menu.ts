/*
 * The menu of a charging station: what it has pages for beside what every
 * node has, each entry shown to whoever may read what its page reads, as
 * CSHTTPAPI asks it - the two pages about connecting both read the
 * connections, and the EVSEs as they stand now read what is going on, which
 * is apart from how the station is set up. The keys it connects with have no
 * entry: they are a tab of the identities. The sign-in, the log, the name
 * servers, the time servers and the certificate store are every node's; see
 * WWCP_Node's start.ts.
 *
 * A module of its own rather than a part of main.ts, so that who is shown
 * what can be asked without starting the web interface.
 */

import { nodeMenu } from '@node/start';
import type { MenuEntry } from '@node/shell';
import { ocppLogMenuEntry } from '@ocpp/pages/ocppLog';
import { deviceModelMenuEntry } from '@ocpp/pages/deviceModel';

export const stationMenu: MenuEntry[] = [
    nodeMenu.configuration([
        nodeMenu.dns,
        nodeMenu.nts,
        nodeMenu.ssh,
        nodeMenu.sshPeers,
        nodeMenu.fileServers,
        { path: '/configuration/v2g',             label: 'V2G',              icon: 'fa-car-side',        permission: [ 'v2g:read' ]          },
        { path: '/configuration/power',           label: 'Grid connection',  icon: 'fa-bolt',            permission: [ 'power:read' ]        },
        { path: '/configuration/display',         label: 'Display',          icon: 'fa-desktop',         permission: [ 'display:read' ]      },
        { path: '/configuration/evses',           label: 'EVSEs',            icon: 'fa-plug',            permission: [ 'evses:read' ]        },
        { path: '/configuration/meters',          label: 'Meters',           icon: 'fa-gauge',           permission: [ 'meters:read' ]       },
        { path: '/configuration/rfid',            label: 'RFID',             icon: 'fa-id-card',         permission: [ 'rfid:read' ]         },
        { path: '/configuration/nameplate',       label: 'Nameplate',        icon: 'fa-tag',             permission: [ 'nameplate:read' ]    },
        { path: '/configuration/commissioning',   label: 'Commissioning',    icon: 'fa-screwdriver-wrench', permission: [ 'commissioning:read' ] },
        { path: '/configuration/connections',     label: 'Connections',      icon: 'fa-network-wired',   permission: [ 'connections:read' ]  },
        // The port a back end connects to, where the station cannot connect to it: the
        // pages every node that serves OCPP has, under the connections.
        { path: '/configuration/ocpp-server',        label: 'Station port',      icon: 'fa-tower-broadcast', permission: [ 'connections:read' ]  },
        { path: '/configuration/ocpp-server/logins', label: 'WebSocket logins',  icon: 'fa-users-gear',      permission: [ 'connections:read' ]  },
        { path: '/configuration/ocpp-server/trust',  label: 'Accepted chains',   icon: 'fa-user-shield',     permission: [ 'certificates:read' ] },
        { path: '/configuration/signer-roles',    label: 'Signer roles',     icon: 'fa-user-shield',     permission: [ 'signatures:read' ]   },
        nodeMenu.certificates,
        nodeMenu.identities,
        // What the web interface shows over HTTPS, where the "web"
        // section says "tls": { "certificate": "store" }, or --https.
        nodeMenu.serverIdentities,
        { path: '/configuration/calibration',     label: 'Calibration',      icon: 'fa-scale-balanced',  permission: [ 'calibration:read' ]  },
        // The charging tickets it starts on by itself, offline.
        { path: '/configuration/tickets',         label: 'Tickets',          icon: 'fa-ticket',          permission: [ 'tickets:read' ]      },
        // Who runs it: its name, the display's language, its party id and country.
        { path: '/configuration/operator',        label: 'Operator',         icon: 'fa-building',        permission: [ 'operator:read' ]     }
    ]),
    // What is going on, apart from how the station is set up: the support,
    // who may see nothing else, sees it too.
    { path: '/evses', label: 'EVSEs', icon: 'fa-charging-station', permission: [ 'state:read' ] },
    // Every OCPP message this station sent and received.
    ocppLogMenuEntry,
    // What the station shows OCPP of itself: its Device Model and its configuration keys, as they are now.
    deviceModelMenuEntry,
    nodeMenu.logs
];
