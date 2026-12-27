import com.qi.phoneaudiobridge.RoutePick
import com.qi.phoneaudiobridge.SubnetSweep
import com.qi.phoneaudiobridge.SweepPlan
import com.qi.phoneaudiobridge.TunnelNets

/**
 * JVM tests for the SHIPPED cross-subnet sweep core (SubnetSweep.kt),
 * FB-6 (v2.2.3). The headline scenario is Gray's: routed home subnets
 * 192.168.23.0/24 + 192.168.88.0/24 + 192.168.99.0/24 — broadcast/mDNS
 * cannot cross, so discovery must unicast-probe candidate /24s in a
 * bounded, priority-first order, in BOTH directions (phone finds PC,
 * PC finds phone — the logic here is shared by both ends).
 */
fun main() {
    var checks = 0
    fun expect(cond: Boolean, label: String) {
        checks++
        check(cond) { "FAILED: $label" }
        println("SWEEP ok: $label")
    }
    fun ip(s: String): Int = SubnetSweep.parseIpv4(s)!!
    fun fmt(v: Int): String = SubnetSweep.formatIpv4(v)

    // ---- IPv4 parse / format ----
    expect(fmt(ip("192.168.23.55")) == "192.168.23.55", "ipv4 round-trip")
    expect(SubnetSweep.parseIpv4("192.168.23") == null, "3-octet rejected by parseIpv4")
    expect(SubnetSweep.parseIpv4("999.1.1.1") == null, "octet >255 rejected")
    expect(SubnetSweep.parseIpv4("abc") == null, "garbage rejected")
    expect(SubnetSweep.parseIpv4("") == null, "empty rejected")

    // ---- subnet derivation from an interface address ----
    expect(fmt(SubnetSweep.subnet24(ip("192.168.23.55"))) == "192.168.23.0", "interface ip -> its /24")
    expect(fmt(SubnetSweep.subnet24(ip("192.168.99.200"))) == "192.168.99.0", "second subnet /24")

    // ---- user spec parsing ----
    expect(SubnetSweep.parseSubnetSpec("192.168.88.0/24") == ip("192.168.88.0"), "spec CIDR /24")
    expect(SubnetSweep.parseSubnetSpec("192.168.88.137") == ip("192.168.88.0"), "spec any host -> its /24")
    expect(SubnetSweep.parseSubnetSpec("192.168.88") == ip("192.168.88.0"), "spec shorthand a.b.c")
    expect(SubnetSweep.parseSubnetSpec(" 192.168.99.0/24 ") == ip("192.168.99.0"), "spec trims whitespace")
    expect(SubnetSweep.parseSubnetSpec("192.168.0.0/16") == null, "spec wider than /24 rejected (sweep bound)")
    expect(SubnetSweep.parseSubnetSpec("10.0.0.0/8") == null, "spec /8 rejected")
    expect(SubnetSweep.parseSubnetSpec("nonsense") == null, "spec garbage rejected")
    expect(SubnetSweep.splitSpecs("192.168.88.0/24, 192.168.99.0/24\n10.0.0.0/24") ==
        listOf("192.168.88.0/24", "192.168.99.0/24", "10.0.0.0/24"), "spec splitting on comma/newline")

    // ---- candidate ordering (discovery hardening, F9): PAIRED subnets
    // first — a paired device's subnet must never be evicted by local
    // (especially virtual/VPN) adapters — then physical local subnets,
    // then virtual local subnets, then the user's extras; dedupe; cap.
    val local = listOf(ip("192.168.23.55"))
    val paired = listOf(ip("192.168.99.40"), ip("192.168.23.90")) // one remote, one local-subnet
    val extras = listOf("192.168.88.0/24", "192.168.23.0/24", "junk")
    val cands = SubnetSweep.candidateSubnets(local, emptyList(), paired, extras)
    expect(cands.map { fmt(it) } == listOf("192.168.99.0", "192.168.23.0", "192.168.88.0"),
        "candidates ordered paired>physical>extra, deduped, junk dropped: ${cands.map { fmt(it) }}")
    val virt = listOf("172.16.0.2", "172.17.0.2", "172.18.0.2", "172.19.0.2", "172.20.0.2", "192.168.56.2").map { ip(it) }
    val evict = SubnetSweep.candidateSubnets(listOf(ip("10.0.0.5")), virt, listOf(ip("192.168.99.40")), listOf("192.168.88.0/24"))
    expect(evict.first() == ip("192.168.99.0") && ip("192.168.99.0") in evict,
        "paired subnet survives a flood of virtual adapters: ${evict.map { fmt(it) }}")
    expect(evict.size == SubnetSweep.MAX_SUBNETS, "cap still holds under virtual flood (${evict.size})")
    expect(evict[1] == ip("10.0.0.0"), "physical local ranks above virtual locals: ${evict.map { fmt(it) }}")
    val typed = SubnetSweep.candidateSubnets(listOf(ip("10.0.0.5")), virt, emptyList(), listOf("100.101.2.3"))
    expect(typed[1] == ip("100.101.2.0"), "what the user typed ranks above virtual adapters")
    expect(SubnetSweep.hostSpecs(listOf("100.101.2.3", "192.168.88.0/24", "192.168.88", "10.0.0.0")) == listOf(ip("100.101.2.3")), "a single address is asked first")

    // ---- the way out while a VPN is up beside the Wi-Fi ----
    fun net(s: String) = s.split('/').let { RoutePick.Prefix(ip(it[0]), it[1].toInt()) }
    val home = listOf(net("192.168.23.55/24"), net("0.0.0.0/0"))
    val split = listOf(net("10.8.0.6/32"), net("10.8.0.0/24"), net("192.168.99.0/24"))
    val full = listOf(net("10.8.0.6/24"), net("0.0.0.0/1"), net("128.0.0.0/1"))
    val mesh = listOf(net("100.64.0.9/32"), net("100.64.0.0/10"))
    fun way(to: String, lan: List<RoutePick.Prefix>, vpn: List<RoutePick.Prefix>) = RoutePick.pick(ip(to), lan, vpn)
    expect(way("192.168.23.7", home, split) == RoutePick.Way.LAN, "a PC at home stays on the Wi-Fi")
    expect(way("10.8.0.1", home, split) == RoutePick.Way.TUNNEL, "a PC in the VPN goes through the VPN")
    expect(way("192.168.99.4", home, split) == RoutePick.Way.TUNNEL, "a network behind the VPN goes through the VPN")
    expect(way("192.168.88.4", home, split) == RoutePick.Way.LAN, "a routed subnet at home stays on the Wi-Fi")
    expect(way("192.168.23.7", home, full) == RoutePick.Way.LAN, "a VPN for everything does not swallow the home network")
    expect(way("192.168.88.4", home, full) == RoutePick.Way.BOTH, "unknown whereabouts: both ways are tried")
    expect(way("100.101.2.3", home, mesh) == RoutePick.Way.TUNNEL, "mesh address")
    expect(way("10.8.0.1", emptyList(), full) == RoutePick.Way.TUNNEL, "VPN over mobile data, no Wi-Fi")
    expect(way("192.168.23.7", home, listOf(net("192.168.23.0/24"))) == RoutePick.Way.BOTH, "the same numbers on both sides: both ways are tried")

    // ---- what is behind a VPN: a phone on mobile data, OpenVPN into the router at home ----
    fun behind(routes: List<RoutePick.Prefix>, vararg dns: String) = TunnelNets.subnets(routes, dns.map { ip(it) }).map { fmt(it) }
    expect(behind(split) == listOf("10.8.0.0", "192.168.99.0"), "the home network comes from the routes of the VPN")
    expect(TunnelNets.routers(split).isEmpty(), "precise routes: nothing to guess")
    expect(SubnetSweep.candidateSubnets(emptyList(), listOf(ip("10.8.0.6")), emptyList(), emptyList(), TunnelNets.subnets(split, emptyList()))
        .map { fmt(it) } == listOf("10.8.0.0", "192.168.99.0"), "and is searched on the first day, without Wi-Fi or a paired PC")
    expect(behind(listOf(net("192.168.8.0/22"))) == listOf("192.168.8.0", "192.168.9.0", "192.168.10.0", "192.168.11.0"), "a /22 is searched completely")
    expect(behind(full, "192.168.50.1", "8.8.8.8") == listOf("10.8.0.0", "192.168.50.0"), "everything through the VPN: its DNS server gives the home network away")
    val guess = TunnelNets.routers(full)
    expect(listOf("192.168.0.1", "192.168.31.1", "192.168.88.1", "192.168.255.254", "10.0.0.1", "10.10.10.1", "172.16.0.1").all { ip(it) in guess } && guess.size < 2500,
        "everything through the VPN: the usual home routers are asked (${guess.size})")
    expect(TunnelNets.routers(listOf(net("192.168.0.0/16"))).let { it.size == 512 && it.all { r -> fmt(r).startsWith("192.168.") } }, "a /16 limits the guesses")
    expect(ip("10.20.77.1") in TunnelNets.routers(listOf(net("10.20.0.0/16"))), "and is covered completely")
    expect(TunnelNets.routers(listOf(net("11.0.0.0/8"), net("12.0.0.0/6"), net("192.0.0.0/9"))).isEmpty(), "a proxy app that leaves private addresses out: nothing to ask")
    expect(TunnelNets.found(listOf(ip("192.168.23.1"), ip("192.168.23.254"))).map { fmt(it) } == listOf("192.168.23.0"), "a router that answers shows its network")
    expect(TunnelNets.found((0..40).map { ip("192.168.$it.1") }).isEmpty(), "an app that answers for everybody shows nothing")
    expect(TunnelNets.hosts(mesh + net("100.101.2.3/32") + net("8.8.8.8/32")).map { fmt(it) } == listOf("100.64.0.9", "100.101.2.3"), "a mesh names its machines")

    val many = (1..10).map { "10.0.$it.0/24" }
    expect(SubnetSweep.candidateSubnets(emptyList(), emptyList(), emptyList(), many).size == SubnetSweep.MAX_SUBNETS,
        "candidates capped at MAX_SUBNETS=${SubnetSweep.MAX_SUBNETS}")

    // ---- probe order: priority first, gateway-ish next, own IP skipped, no .0/.255 ----
    val net = ip("192.168.88.0")
    val own = setOf(ip("192.168.88.55"))
    val order = SubnetSweep.probeOrder(net, listOf(ip("192.168.88.40"), ip("192.168.23.9")), own)
    expect(order.first() == ip("192.168.88.40"), "paired last IP in this subnet probed first")
    expect(ip("192.168.23.9") !in order, "priority host from another subnet not in this queue")
    expect(order[1] == ip("192.168.88.1") && order[2] == ip("192.168.88.254"), "gateway-ish .1/.254 next")
    expect(ip("192.168.88.55") !in order, "own IP never probed")
    expect(ip("192.168.88.0") !in order && ip("192.168.88.255") !in order, "network/broadcast never probed")
    expect(order.size == 253 && order.toSet().size == 253, "254 hosts minus own IP, no duplicates (${order.size})")
    val orderNoOwn = SubnetSweep.probeOrder(net, emptyList(), emptySet())
    expect(orderNoOwn.size == 254, "full /24 = 254 probe targets")

    // ---- plan: round-robin batches respect the budget and interleave subnets ----
    val plan = SweepPlan()
    val nets = SubnetSweep.candidateSubnets(local, emptyList(), paired, extras)
    val prio = listOf(ip("192.168.99.40"))
    plan.reset(nets, prio, setOf(ip("192.168.23.55")))
    expect(plan.subnetCount == 3, "plan holds 3 candidate subnets")
    val total = plan.remainingCount()
    expect(total == 254 * 3 - 1, "total probes bounded: 3 subnets x 254 - own = $total")
    val batch = plan.nextBatch(30)
    expect(batch.size == 30, "batch respects budget (30)")
    expect(batch.first() == ip("192.168.99.40"), "round-robin starts with first (paired) subnet's priority head")
    expect(batch.contains(ip("192.168.99.40")), "paired priority host probed in the FIRST batch")
    // drain the cycle: every target probed exactly once, then complete
    val seen = HashSet<Int>(batch)
    while (!plan.isCycleComplete()) {
        val b = plan.nextBatch(64)
        check(b.isNotEmpty()) { "FAILED: batch empty before cycle complete" }
        for (h in b) check(seen.add(h)) { "FAILED: host probed twice in one cycle: ${fmt(h)}" }
    }
    expect(seen.size == total, "cycle probes every target exactly once ($total)")
    expect(plan.nextBatch(10).isEmpty(), "no probes after cycle completes")

    // ---- noteResponse: an answered host leaves the current cycle only ----
    val plan2 = SweepPlan()
    plan2.reset(listOf(ip("192.168.88.0")), listOf(ip("100.101.2.3"), ip("192.168.88.7"), ip("100.64.0.9")), setOf(ip("100.64.0.9")))
    expect(plan2.nextBatch(2) == listOf(ip("100.101.2.3"), ip("192.168.88.7")) && plan2.remainingCount() == 253, "a machine outside of all subnets is asked as well, this phone itself never")
    plan2.reset(listOf(ip("192.168.88.0")), emptyList(), emptySet())
    plan2.noteResponse(ip("192.168.88.40"))
    var drained = 0
    while (!plan2.isCycleComplete()) {
        val b = plan2.nextBatch(50)
        check(ip("192.168.88.40") !in b) { "FAILED: answered host re-probed within the cycle" }
        drained += b.size
    }
    expect(drained == 253, "answered host skipped this cycle (253 of 254)")
    plan2.beginCycle()
    expect(plan2.remainingCount() == 254, "next cycle re-probes everyone (presence must stay fresh)")

    // ---- reset with new candidates replaces the plan ----
    plan2.reset(listOf(ip("192.168.23.0")), emptyList(), setOf(ip("192.168.23.55")))
    expect(plan2.subnetCount == 1 && plan2.remainingCount() == 253, "reset rebuilds queues from new candidates")

    println("SWEEP TESTS ALL PASSED ($checks checks)")
}
