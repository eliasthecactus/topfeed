# Azure

Reads virtual machines. Other Azure resources (App Services, databases, storage) are not read.

| | |
| --- | --- |
| Connection | Azure Resource Manager (`management.azure.com`) with an app registration (certificate or client secret). TopFeed lists the subscriptions the app can read and asks Azure Resource Graph for their VMs, network interfaces and disks, up to 1'000 rows per request: the number of requests hardly grows with the number of VMs. |
| Permissions | The role **Reader** on the subscriptions or on a management group, or a custom role with four read actions (without `Microsoft.Compute/disks/read` the VMs have no drives). No Graph permission. The steps are on the Integrations page under "How to set it up with least privilege". |
| What is read | VM name, size, region, resource group, subscription, tags, operating system, hostname, power state, private IP addresses, MAC addresses and the managed disks with size and kind. Not CPU and memory: Azure only gives the size, for example `Standard_D2s_v5`. |
| Record ID | The VM ID (`vmId`). It stays when the VM is moved to another resource group. |
| Identifiers for matching | The VM ID, which is the SMBIOS UUID the VM sees itself, so the push agent's record of the same VM has it too; MAC addresses of the network interfaces; hostname. Azure gives no serial number. |
| Last seen | Now if the VM is running. A VM that is off keeps the date it was last seen running. |
| Disabled | Not available. |
| Extra fields | `vm_name`, `azure_vm_size`, `azure_region`, `azure_resource_group`, `azure_subscription`, `azure_resource_id` and `power_state` (`powered_on`, `powered_off` as for vCenter). |
| Tags | Each tag becomes a value of its own: the tag `CostCenter` arrives as `azure_tag_costcenter`. Add it as a field on the [Fields](../admin/fields.md) page ("Values without a field") to map it to TOPdesk. |

**How a VM finds its asset.** With a push agent on the VM: by the VM ID. With CrowdStrike or Intune on it and the same hostname: by the name together with the MAC address. Otherwise by the name with [enough evidence](../guide/matching.md#step-3-hostname-with-evidence), or it waits as a "Possible match" for your decision, once per VM. Open ones are compared again once a day, so a VM whose CrowdStrike record arrives later links without your decision.

**What is left out.** VMs of scale sets with flexible orchestration, unless you switch them on; they come and go with the load. Those with uniform orchestration, for example AKS nodes, are never read. VMs with the tag you enter under "Leave out VMs with this tag".

**A VM that is off.** Azure reports the exact operating system and the hostname inside the VM only while it runs. What was read then stays. For a VM TopFeed never saw running, the image and the configured name are used.

**Windows 10 and 11** in Azure (Azure Virtual Desktop) count as computers, everything else as virtual servers.

**When a subscription disappears.** If the app can no longer read any subscription, the run fails and every record stays. If it loses one of several, its VMs look deleted, unless you list the subscriptions in the settings: then a listed one that cannot be read makes the run incomplete, and nothing is deleted.

> [!WARNING]
> **Not tested against a real tenant**
>
> Requests and field names follow Microsoft's documentation. Use "Test connection", which counts the VMs, and check the first records on the Devices page.

## Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `tenantId` | | Entra tenant |
| `clientId` | | App registration with the role Reader on the subscriptions |
| `certificatePath`, `certificateThumbprint`, `certificatePassword` | | Certificate credential |
| `clientSecret` | | Alternative to the certificate (secret) |
| `subscriptions` | all the app can read | IDs or names, separated by commas |
| `excludeTag` | | Leave out VMs with this tag: a name, or `name=value` |
| `includeScaleSets` | off | Read the VMs of scale sets with flexible orchestration |
