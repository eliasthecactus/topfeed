# vCenter

| | |
| --- | --- |
| Connection | vCenter REST API (`/api/vcenter/...`) with user name and password. Certificate validation is on by default. |
| What is read | Clusters, hosts and virtual machines. For each VM the details with the virtual disks, the guest identity (hostname, OS, IP) the guest's file systems with their used space, and the IP addresses, gateway, DNS servers and DHCP of each adapter (all only while VMware Tools run; VMware documents the network details from vCenter 7.0 U2). The names of the networks come from `/api/vcenter/network`. VMs whose name matches the exclude pattern (default `^vCLS`) are skipped. VM details are read with 4 parallel requests by default (1 to 16). Host hardware (serial, model) can be read through the SOAP API if `hostHardwareViaSoap` is on. |
| Notes | Optional (`includeNotes`, off by default). The notes of each VM become the field `description`. Line breaks become spaces. What Veeam Backup writes into the notes after each backup ("Veeam Backup: Job name: ...") is left out, because its time changes with every backup. The REST API does not have the notes, so they are read through SOAP (`/sdk`) with the same user; the read-only role is enough. If they cannot be read, the notes read before stay and the run shows a warning. If `description` is mapped to TOPdesk, the notes can replace the text from Active Directory there. To have both, see [Descriptions of all sources](../guide/merging.md#descriptions-of-all-sources). |
| Record ID | VM: the instance UUID. Host: the managed object reference. |
| Identifiers for matching | VM: instance UUID, BIOS UUID, a serial of the form `VMware-<bytes>` derived from the BIOS UUID, MAC addresses of the virtual adapters, guest hostname. Host: serial number and hostname. |
| Last seen | VM: now if powered on. Host: now if connected. |
| Disabled | Not available. |
| Extra fields | The name of the VM (`vm_name`), also when it has [no hostname](#virtual-machines-without-a-hostname). Cluster, hypervisor host and power state. These fields come from vCenter only. They drive the relation between a VM asset and its host or cluster asset. |

**Windows 10 and 11** and other Windows versions for workstations (virtual desktops) count as computers, everything else as virtual servers. Without VMware Tools, the operating system chosen in the settings of the VM decides.

## Virtual machines without a hostname

vCenter knows the hostname and the IP addresses of a VM only from VMware Tools. In a VM where they are not installed or do not run, for example an appliance, TopFeed gets no hostname. It then matches the VM by its serial number and IDs only. If TOPdesk has no asset with them, the VM is listed under **Not in TOPdesk** with its name in vCenter.

The name in vCenter is the field `vm_name`. It can differ from the hostname, so TopFeed never matches the VM by it and does not write it as the hostname. When you create an asset for the VM on the Devices page, it is the proposed asset name, in capitals like every other. To link the VM to an asset that exists, enter its serial number (`VMware-42 1a ...`) in the TOPdesk asset, or link it by hand on the Devices page.

## Errors

If reading a single VM fails, the result is marked incomplete and no record is deleted in that run.

**"refused the user name or password" (HTTP 401)**: the usual causes are a user name without its domain, a locked account, or a user of an external identity provider (AD FS, Entra ID, Okta), who cannot sign in with a password through the API. Use a local `vsphere.local` user then.

**"accepted the user name and password, but refuses to show ..." (HTTP 401 or 403)**: the sign-in works, but the user most likely has no role in vCenter. Add it under **Administration > Access Control > Global Permissions** with the role **Read-only** and **Propagate to children**.

## Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `baseUrl` | | vCenter address |
| `username` | | Account with a read-only role |
| `password` | | Secret |
| `validateCertificate` | `true` | Check the TLS certificate |
| `hostHardwareViaSoap` | `false` | Read ESXi serial, vendor and model through SOAP |
| `includeNotes` | off | Read the notes of the virtual machines as `description` |
| `excludeVmNameRegex` | `^vCLS` | VMs to skip |
| `parallelism` | 4 | Parallel VM requests, 1 to 16 |

Use an account with a read-only role, with its domain in the user name (`svc-topfeed@vsphere.local`).
