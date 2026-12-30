"""Generate tiny deterministic RAR/encrypted-7z test fixtures for CoreTests.

Invoke with: py tests/coretests/generate_archive_fixtures.py
Requires WinRAR (Rar.exe) for .rar fixtures and 7-Zip (7z.exe) for AES-256 encrypted .7z fixtures.
"""
from pathlib import Path
import random
import shutil
import struct
import subprocess
import sys
import tempfile

FIXTURES_DIR = Path(__file__).parent / "Fixtures"
RAR_CANDIDATES = [
    Path(r"C:\Program Files\WinRAR\Rar.exe"),
    Path(r"C:\Program Files (x86)\WinRAR\Rar.exe"),
]
SEVENZ_CANDIDATES = [
    Path(r"C:\Program Files\7-Zip\7z.exe"),
    Path(r"C:\Program Files (x86)\7-Zip\7z.exe"),
]


def find_exe(candidates, label):
    for p in candidates:
        if p.exists():
            return str(p)
    found = shutil.which(label)
    if found:
        return found
    raise FileNotFoundError(f"Could not find {label} in {candidates}")


def build_sfo(items):
    count = len(items)
    key_tab = 0x14 + count * 0x10
    key_bytes = bytearray()
    key_offs = []
    for k, _ in items:
        key_offs.append(len(key_bytes))
        key_bytes.extend(k.encode("ascii") + b"\x00")
    while len(key_bytes) % 4 != 0:
        key_bytes.append(0)
    data_tab = key_tab + len(key_bytes)
    data_bytes = bytearray()
    data_offs = []
    for _, v in items:
        data_offs.append(len(data_bytes))
        data_bytes.extend(v.encode("utf-8") + b"\x00")
        while len(data_bytes) % 4 != 0:
            data_bytes.append(0)
    buf = bytearray(data_tab + len(data_bytes))
    buf[0:4] = b"\x00PSF"
    struct.pack_into("<IIII", buf, 4, 0x101, key_tab, data_tab, count)
    for i, (_, v) in enumerate(items):
        o = 0x14 + i * 0x10
        vlen = len(v.encode("utf-8")) + 1
        struct.pack_into("<HHIII", buf, o, key_offs[i], 0x0204, vlen, vlen, data_offs[i])
    buf[key_tab:key_tab + len(key_bytes)] = key_bytes
    buf[data_tab:data_tab + len(data_bytes)] = data_bytes
    return bytes(buf)


def build_ps4_pkg(content_id, title, title_id, category="gd", version="01.00", pad_size=4096, seed=1):
    sfo = build_sfo([
        ("TITLE", title),
        ("CONTENT_ID", content_id),
        ("TITLE_ID", title_id),
        ("CATEGORY", category),
        ("APP_VER", version),
    ])
    icon = b"\x89PNG\r\n\x1a\n" + b"\x00\x00\x00\rIHDR" + b"\x01\x02\x03\x04"
    entries = [(0x1000, "param.sfo", sfo), (0x1200, "icon0.png", icon)]

    header_size = 0x5A0
    count = len(entries) + 1
    table_off = header_size
    table_size = count * 0x20
    nt = bytearray()
    name_offs = []
    for _, name, _ in entries:
        name_offs.append(len(nt))
        nt.extend(name.encode("ascii") + b"\x00")
    nt_off = table_off + table_size
    data_start = nt_off + len(nt)
    data = bytearray()
    data_offs = []
    for _, _, payload in entries:
        data_offs.append(len(data))
        data.extend(payload)
        while len(data) % 16 != 0:
            data.append(0)

    total = max(data_start + len(data), 0x1000, pad_size)
    pkg = bytearray(total)
    pkg[0:4] = b"\x7fCNT"
    struct.pack_into(">I", pkg, 0x10, count)
    struct.pack_into(">I", pkg, 0x18, table_off)
    cid_b = content_id.encode("ascii")[:0x30]
    pkg[0x40:0x40 + len(cid_b)] = cid_b

    o = table_off
    struct.pack_into(">IIIIII", pkg, o, 0x0200, 0, 0, 0, nt_off, len(nt))
    o += 0x20
    for i, (eid, _, payload) in enumerate(entries):
        struct.pack_into(">IIIIII", pkg, o, eid, name_offs[i], 0, 0, data_start + data_offs[i], len(payload))
        o += 0x20
    pkg[nt_off:nt_off + len(nt)] = nt
    pkg[data_start:data_start + len(data)] = data
    for i in range(32):
        pkg[0xFE0 + i] = (i + seed) & 0xFF
    tail_start = max(data_start + len(data), 0x1000)
    if tail_start < total:
        rng = random.Random(seed)
        pkg[tail_start:total] = rng.randbytes(total - tail_start)
    return bytes(pkg)


def run(cmd, cwd):
    res = subprocess.run(cmd, cwd=cwd, capture_output=True, text=True)
    if res.returncode != 0:
        raise RuntimeError(f"Command failed ({res.returncode}): {' '.join(cmd)}\n{res.stdout}\n{res.stderr}")


def main():
    rar_exe = find_exe(RAR_CANDIDATES, "rar")
    sevenz_exe = find_exe(SEVENZ_CANDIDATES, "7z")
    FIXTURES_DIR.mkdir(parents=True, exist_ok=True)
    for old in FIXTURES_DIR.iterdir():
        if old.is_file():
            old.unlink()

    with tempfile.TemporaryDirectory(prefix="pkgsender_fix_") as tmp_s:
        tmp = Path(tmp_s)
        single = tmp / "CUSA00001_Sample.pkg"
        single.write_bytes(build_ps4_pkg("UP0001-CUSA00001_00-SAMPLEGAME000001", "Sample Game", "CUSA00001", seed=1))

        # Incompressible random tail ensures multi-part splits produce >=2 volumes cleanly.
        big = tmp / "CUSA00002_Split.pkg"
        big.write_bytes(build_ps4_pkg("UP0001-CUSA00002_00-SPLITGAME0000002", "Split Game", "CUSA00002", pad_size=12000, seed=2))

        bundle = tmp / "bundle"
        (bundle / "base").mkdir(parents=True)
        (bundle / "update").mkdir(parents=True)
        (bundle / "base" / "CUSA00010_Base.pkg").write_bytes(
            build_ps4_pkg("UP0001-CUSA00010_00-BASEGAME00000010", "Base Game", "CUSA00010", category="gd", version="01.00", seed=10)
        )
        (bundle / "update" / "CUSA00010_Patch.pkg").write_bytes(
            build_ps4_pkg("UP0001-CUSA00010_00-BASEGAME00000010", "Base Game", "CUSA00010", category="gp", version="01.05", seed=11)
        )
        (bundle / "readme.txt").write_text("ignore me", encoding="utf-8")

        # 1) Single RAR5
        run([rar_exe, "a", "-ma5", "-ep", "-idq", str(FIXTURES_DIR / "ps4_single.rar"), str(single)], cwd=tmp)

        # 2) Multi-PKG RAR5 with nested paths
        run([rar_exe, "a", "-ma5", "-r", "-idq", str(FIXTURES_DIR / "multi_pkg.rar"), "base", "update", "readme.txt"], cwd=bundle)

        # 3) Multi-part RAR5 (part1.rar + part2.rar)
        run([rar_exe, "a", "-ma5", "-ep", "-v7k", "-idq", str(FIXTURES_DIR / "multipart.rar"), str(big)], cwd=tmp)

        # Note: RAR 7.x removed RAR4 creation (-ma4) and -vn old-style (.r00) naming;
        # old-style .rar/.r00/.r01 volume resolution is tested via synthetic files in unit tests.

        # 4) Content-encrypted RAR5 (-psecret123)
        run([rar_exe, "a", "-ma5", "-ep", "-psecret123", "-idq", str(FIXTURES_DIR / "encrypted_content.rar"), str(single)], cwd=tmp)

        # 5) Header-encrypted RAR5 (-hpsecret123)
        run([rar_exe, "a", "-ma5", "-ep", "-hpsecret123", "-idq", str(FIXTURES_DIR / "encrypted_header.rar"), str(single)], cwd=tmp)

        # 6) AES-256 encrypted 7z (content + header encrypted)
        run([sevenz_exe, "a", "-t7z", "-mhe=on", "-psecret123", str(FIXTURES_DIR / "encrypted_header.7z"), str(single)], cwd=tmp)
        run([sevenz_exe, "a", "-t7z", "-psecret123", str(FIXTURES_DIR / "encrypted_content.7z"), str(single)], cwd=tmp)

        # 7) True solid multi-PKG RAR5 & 7z where entry #2 has NO "CUSA" in its filename
        solid_dir = tmp / "solid"
        (solid_dir / "01_base").mkdir(parents=True)
        (solid_dir / "02_update").mkdir(parents=True)
        solid_base_bytes = build_ps4_pkg(
            "UP0001-CUSA91001_00-SOLIDBASEGAME001", "Solid Base", "CUSA91001",
            category="gd", version="01.00", pad_size=20480, seed=41
        )
        solid_patch_bytes = build_ps4_pkg(
            "UP0001-CUSA91001_00-SOLIDBASEGAME001", "Solid Patch", "CUSA91001",
            category="gp", version="01.05", pad_size=20480, seed=42
        )
        # Share a compressible prefix slice between base and patch so solid compression is unmistakable.
        shared_tail = (b"SOLID_SHARED_BLOCK_0123456789ABCDEF" * 400)[:14000]
        solid_base_bytes = solid_base_bytes[:4096] + shared_tail + solid_base_bytes[4096 + len(shared_tail):]
        solid_patch_bytes = solid_patch_bytes[:4096] + shared_tail + solid_patch_bytes[4096 + len(shared_tail):]
        (solid_dir / "01_base" / "CUSA91001_Base.pkg").write_bytes(solid_base_bytes)
        (solid_dir / "02_update" / "patch_v1.05.pkg").write_bytes(solid_patch_bytes)
        (FIXTURES_DIR / "solid_patch_expected.bin").write_bytes(solid_patch_bytes)

        run([rar_exe, "a", "-ma5", "-s", "-r", "-idq", str(FIXTURES_DIR / "solid_multi.rar"), "01_base", "02_update"], cwd=solid_dir)
        run([sevenz_exe, "a", "-t7z", "-ms=on", str(FIXTURES_DIR / "solid_multi.7z"), "01_base", "02_update"], cwd=solid_dir)

        # 8) Store-encrypted (>128 KiB) RAR5, 7z, and ZipCrypto ZIP for wrong-password detection
        big_store = tmp / "CUSA92001_StoreEnc.pkg"
        big_store.write_bytes(
            build_ps4_pkg("UP0001-CUSA92001_00-STOREENCBIG00001", "Store Enc", "CUSA92001", pad_size=160 * 1024, seed=55)
        )
        run([rar_exe, "a", "-ma5", "-m0", "-ep", "-psecret123", "-idq", str(FIXTURES_DIR / "store_encrypted_big.rar"), str(big_store)], cwd=tmp)
        run([sevenz_exe, "a", "-t7z", "-mx0", "-psecret123", str(FIXTURES_DIR / "store_encrypted_big.7z"), str(big_store)], cwd=tmp)
        run([sevenz_exe, "a", "-tzip", "-mx0", "-mem=ZipCrypto", "-psecret123", str(FIXTURES_DIR / "store_encrypted_big_zipcrypto.zip"), str(big_store)], cwd=tmp)

    print("Generated fixtures:")
    for f in sorted(FIXTURES_DIR.iterdir()):
        print(f"  {f.name} ({f.stat().st_size} bytes)")


if __name__ == "__main__":
    sys.exit(main() or 0)
