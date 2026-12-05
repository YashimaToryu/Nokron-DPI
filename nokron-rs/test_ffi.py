import ctypes, json, sys

dll = ctypes.CDLL(r"C:\Projects\ZapretGUI\nokron-rs\target\release\nokron_core.dll")

dll.nokron_free_string.argtypes = [ctypes.c_void_p]
dll.nokron_latency_stats.argtypes = [ctypes.POINTER(ctypes.c_int64), ctypes.c_size_t]
dll.nokron_latency_stats.restype = ctypes.c_void_p
dll.nokron_normalize_domains.argtypes = [ctypes.c_char_p]
dll.nokron_normalize_domains.restype = ctypes.c_void_p
dll.nokron_anonymize.argtypes = [ctypes.c_char_p]
dll.nokron_anonymize.restype = ctypes.c_void_p
dll.nokron_measure_tcp.argtypes = [ctypes.c_char_p, ctypes.c_uint16, ctypes.c_uint32]
dll.nokron_measure_tcp.restype = ctypes.c_int64

failures = []


def take(ptr):
    if not ptr:
        return None
    s = ctypes.string_at(ptr).decode("utf-8")
    dll.nokron_free_string(ptr)
    return s


def check(name, cond, detail=""):
    if cond:
        print(f"  OK   {name}")
    else:
        print(f"  FAIL {name}  {detail}")
        failures.append(name)


out = []

print("== latency_stats ==")
cases = {
    (10, 20, 20, 30, 100): {"n": 5, "min": 10, "max": 100, "p50": 20, "p95": 100},
    (5,): {"n": 1, "min": 5, "max": 5, "p50": 5, "p95": 5},
    (-1, -1): {"n": 0},
}
for samples, expect in cases.items():
    arr = (ctypes.c_int64 * len(samples))(*samples)
    d = json.loads(take(dll.nokron_latency_stats(arr, len(samples))))
    ok = all(d.get(k) == v for k, v in expect.items())
    check(f"stats {samples}", ok, d)

d = json.loads(take(dll.nokron_latency_stats(None, 0)))
check("stats пустой вход", d.get("n") == 0, d)

# джиттер: [10,10,10,10] должно быть 0
arr = (ctypes.c_int64 * 4)(10, 10, 10, 10)
d = json.loads(take(dll.nokron_latency_stats(arr, 4)))
check("джиттер ровных замеров = 0", abs(d.get("jitter", -1)) < 0.001, d)

print("== normalize_domains ==")
sample = """# комментарий
https://rutracker.org/forum/index.php
Example.COM
*.discord.com
sub.example.co.uk:8443
не-домен
1.2.3.4
example.com/path?x=1
  spaced.domain.ru  
example.com
"""
res = json.loads(take(dll.nokron_normalize_domains(sample.encode())))
check("total = 9", res["total"] == 9, res)
check("valid = 8", res["valid"] == 8, res)
check("duplicates = 2", res["duplicates"] == 2, res)
check("invalid = ['не-домен']", res["invalid"] == ["не-домен"], res)

print("== anonymize ==")
text = (
    "ip 192.168.1.55 и 10.0.0.1:8080, mac 00:1A:2B:3C:4D:5E и aa-bb-cc-dd-ee-ff "
    "путь C:\\Users\\Kirill\\AppData\\Local\\Nokron\\logs\\x.txt и D:\\Users\\Kirill\\y "
    "сервер 162.254.193.98:27058, ipv6 fe80::1c2b:3c4d:5e6f:7081 и ::1 "
    "время 11:52:03 версия 1.5.1"
)
anon = take(dll.nokron_anonymize(text.encode()))
print("  =>", anon)
check("IPv4 192.168.1.55 скрыт", "192.168.1.55" not in anon)
check("IPv4 10.0.0.1 скрыт", "10.0.0.1" not in anon)
check("MAC с двоеточиями скрыт", "00:1A:2B:3C:4D:5E" not in anon)
check("MAC с дефисами скрыт", "aa-bb-cc-dd-ee-ff" not in anon)
check("путь C:\\Users\\Kirill скрыт", "Kirill" not in anon)
check("IPv6 скрыт", "fe80::" not in anon and "::1" not in anon)
check("пара ip:port → SRV", "162.254.193.98" not in anon and "SRV_" in anon)
check("время 11:52:03 сохранено", "11:52:03" in anon)
check("версия 1.5.1 сохранена", "1.5.1" in anon)

print("== measure_tcp (старые функции живы) ==")
for host in (b"www.google.com", b"discord.com"):
    ms = dll.nokron_measure_tcp(host, 443, 4000)
    check(f"tcp {host.decode()} > 0", ms > 0, ms)

print()
if failures:
    print("ПРОВАЛЕНО:", ", ".join(failures))
    sys.exit(1)
print("ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ")
