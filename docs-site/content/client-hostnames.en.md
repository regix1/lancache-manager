# Client Hostnames { #client-hostnames }

This page shows how to display client names instead of IP addresses, and how to add the reverse DNS (PTR) records that the lookup needs. It is for admins who run or can configure the DNS server on their network.

## Turn on hostname lookup

1. Open **Management → Clients**.
2. Select the **Hostname lookup** row above the search box, beside the **Prefill traffic** row.
3. In the **Hostname lookup** pane, turn on **Show client hostnames**.

Wherever the app would show a raw address such as `172.16.2.111`, it shows a name instead, if your network's DNS server can supply one.

## What the setting does

When the setting is on, the app asks your network's DNS server for the name of each client address. If the server has no name, the page keeps showing the address. The setting is off by default.

A saved nickname always wins over a DNS-supplied name, and a DNS-supplied name always wins over the raw address.

On a very large network, only the most recently active clients are looked up at one time, which limits the number of queries your DNS server receives. When that limit is reached, the **Clients** page says so, and the clients past it keep showing their addresses until a later refresh.

## Why a DNS rewrite alone is not enough

A DNS rewrite that points `test.lan` at `172.16.2.111` is a **forward** record. It gives the address for a name.

Hostname lookup needs the opposite: a **reverse** record, also called a **PTR record**, which gives the name for an address. The two records are separate, and creating one does not create the other. Most DNS servers, including the `lancache-dns` container, create only forward records unless you ask for a reverse one.

A working `test.lan → 172.16.2.111` rewrite therefore does nothing for this setting on its own. You need a PTR record for `172.16.2.111` that points back to `test.lan`.

## Building the reverse zone name

A PTR record is not stored under `test.lan`. It is stored under a special zone built from the address itself, called `in-addr.arpa`. To build the name, reverse the four numbers in the address and add `.in-addr.arpa`.

For `172.16.2.111`:

```text
Address:              172.16.2.111
Reverse the numbers:   111.2.16.172
Add the suffix:        111.2.16.172.in-addr.arpa
```

`111.2.16.172.in-addr.arpa` is the name you create a PTR record for, and the answer you put there is `test.lan`.

## Adding the reverse record

Add the reverse record on your network's DNS server. LANCache Manager cannot create it.

- **Routers that run dnsmasq** (OpenWrt and many vendor firmwares) create one automatically, alongside the forward name, for every device they give an address to over DHCP.
- **Other routers, and static addresses,** need a record added by hand. Look for "reverse DNS" or "PTR records" in your DNS server's documentation.

## dnsmasq, OpenWrt, and Pi-hole

These all run on the same underlying software (`dnsmasq`), so the same line works on each.

Use `host-record`, not `address`:

```text
host-record=test.lan,172.16.2.111
```

`host-record` creates the forward record **and** the reverse (PTR) record together, in one line.

A plain rewrite line only creates the forward record:

```text
address=/test.lan/172.16.2.111
```

If your rewrite uses `address=`, change it to `host-record=`. The PTR record is then created with the forward record.

## Checking the records

Run these commands from any machine on your network to see which record is missing.

1. Check the forward record:

    ```bash
    nslookup test.lan
    ```

2. Check the reverse (PTR) record, which is the one hostname lookup needs:

    ```bash
    nslookup -type=PTR 111.2.16.172.in-addr.arpa
    ```

The second command returns `test.lan` when the PTR record exists. If the first command returns an address and the second returns "Non-existent domain" or "NXDOMAIN", only the forward record exists. Add the PTR record as described above, then run the second command again.

## Routers that redirect port 53

Some routers redirect every DNS request on the network to one server, no matter which server a device is configured to use. On such a network, pointing a device at a different DNS server changes nothing, because every device gets its answers from the same server.

To check, query a DNS server address that does not exist on your network:

```bash
nslookup test.lan 172.16.99.99
```

If you still get an answer, your router is redirecting DNS traffic to a server it has chosen. Changing the DNS settings in LANCache Manager does not help on this network, because every query ends up at that same server.

## If no client names appear

The app builds a short list of DNS servers and asks them in order, at most eight of them:

1. The address you set in **DNS server to ask**, if you set one.
2. The DNS servers this host is configured to use. Running on the machine itself, that is whatever DHCP handed it; in a container, that is usually Docker's own resolver, which forwards to the host's.
3. The gateways this host routes through. Running on the machine itself or with host networking, that is your LAN router. In a bridge-networked container it is the Docker bridge, which answers nothing and costs one query.
4. The Docker host, from `host.docker.internal`. This is how a bridge-networked manager reaches a resolver running on the machine beside it.
5. Running containers that publish DNS port 53.
6. The `.1` and `.254` of each subnet a client was seen in. Every private network uses those two conventions, so no address is built in: the subnets come from your own clients. This is what reaches a home router's DHCP names from inside a container, where the routing table only ever shows the Docker bridge.

The app follows these rules when it asks:

- After a "name does not exist" answer, the app asks the next server. A cache-only DNS server with no reverse records does not hide the server that has them.
- A server that returns a name is asked first next time.
- Only private and loopback addresses are asked, so these lookups never reach public DNS.
- The app contacts nothing beyond that list and never scans the client subnets.

If **nothing** shows a name, the usual cause is that none of those servers hold reverse records. On a router that runs dnsmasq, check that naming DHCP devices is turned on.

If you know which server holds the records:

1. Open the **Hostname lookup** pane on **Management → Clients**.
2. Enter the server's address in **DNS server to ask**.
3. Click the pane's **Save**.

The app then asks that server first.

Some devices do not answer name queries by any method. If a machine has no reverse record and does not respond to a direct name query, its name cannot be discovered automatically. Give it a nickname instead.

## Limit which servers are asked

Two switches in the **Hostname lookup** pane control steps 4 to 6 of the list above:

| Switch | Covers | When it is off |
|---|---|---|
| **Ask Docker for DNS servers** | Steps 4 and 5 | Client name lookups do not use the Docker socket. |
| **Ask the router on each client subnet** | Step 6, the only addresses the app works out for itself | The app no longer asks the `.1` and `.254` addresses. |

## Client names and guests

Guest sessions see raw addresses everywhere unless you turn on **Show client names to guests**. It is off by default, so a guest cannot read a list of the machines on your network.

While it is off, the server answers a guest as though the lookup were turned off. A guest is never told which DNS servers the app is configured to ask.
