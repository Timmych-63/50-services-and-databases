"""Check the runner's Linux network namespace without contacting external systems."""
from pathlib import Path

rows = Path("/proc/net/route").read_text().splitlines()[1:]
assert not any(row.split()[1] == "00000000" for row in rows), "unexpected IPv4 default route"
ipv6 = Path("/proc/net/ipv6_route")
if ipv6.exists():
    # Kernel reject/unreachable routes (flag 0x200) are not usable defaults.
    for row in ipv6.read_text().splitlines():
        parts = row.split()
        if parts[0] == "0" * 32 and parts[1] == "00":
            assert int(parts[8], 16) & 0x200 or parts[-1] == "lo", "unexpected IPv6 default route"
assert not Path("/var/run/docker.sock").exists(), "Docker socket mounted into runner"
print("PASS: no usable default route detected, no Docker socket; network inspect required separately")
