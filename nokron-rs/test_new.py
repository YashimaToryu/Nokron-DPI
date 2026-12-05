import ctypes, json, os, sys

dll = os.path.join(os.path.dirname(__file__), "target", "release", "nokron_core.dll")
lib = ctypes.CDLL(dll)
lib.nokron_free_string.argtypes = [ctypes.c_void_p]
lib.nokron_free_string.restype = None

def take(ptr):
    if not ptr:
        return None
    s = ctypes.cast(ptr, ctypes.c_char_p).value.decode("utf-8", "replace")
    lib.nokron_free_string(ptr)
    return s

# --- parse_target ---
lib.nokron_parse_target.argtypes = [ctypes.c_char_p]
lib.nokron_parse_target.restype = ctypes.c_void_p
for spec in ["https://rutracker.org/forum/index.php", "discord.com:50050", "example.com", "1.2.3.4:27015", ""]:
    out = take(lib.nokron_parse_target(spec.encode("utf-8")))
    print("parse_target", repr(spec), "->", out)

# --- score_strategy ---
lib.nokron_score_strategy.argtypes = [ctypes.POINTER(ctypes.c_int64), ctypes.c_size_t, ctypes.c_uint32, ctypes.c_uint32]
lib.nokron_score_strategy.restype = ctypes.c_void_p
def score_strategy(times, probes, ok):
    arr = (ctypes.c_int64 * len(times))(*times) if times else None
    return take(lib.nokron_score_strategy(arr, len(times), probes, ok))
print("score_strategy [120,130,125,140,135] 5/5 ->", score_strategy([120,130,125,140,135], 5, 5))
print("score_strategy [] 0/5 ->", score_strategy([], 5, 0))

# --- score_game ---
lib.nokron_score_game.argtypes = [ctypes.POINTER(ctypes.c_int64), ctypes.c_size_t, ctypes.c_uint32]
lib.nokron_score_game.restype = ctypes.c_void_p
def score_game(lat, fail):
    arr = (ctypes.c_int64 * len(lat))(*lat) if lat else None
    return take(lib.nokron_score_game(arr, len(lat), fail))
print("score_game [40..50] 0 fail ->", score_game([40,42,45,48,50], 0))
print("score_game [] 10 fail ->", score_game([], 10))
print("score_game high jitter ->", score_game([10,80,15,90,12], 0))

# --- order_smart ---
lib.nokron_order_smart.argtypes = [ctypes.c_char_p]*4
lib.nokron_order_smart.restype = ctypes.c_void_p
items = "\n".join(["general (ALT).bat", "general (EXP).bat", "general (SIMPLE FAKE).bat", "general (FAKE TLS AUTO).bat", "general.bat"])
print("order_smart no hist ->", take(lib.nokron_order_smart(items.encode(), b"", b"", "general (ALT).bat\ngeneral (SIMPLE FAKE).bat".encode())))
print("order_smart hist ->", take(lib.nokron_order_smart(items.encode(), "general (EXP).bat".encode(), "general (EXP).bat\t88\ngeneral.bat\t70".encode(), b"")))
