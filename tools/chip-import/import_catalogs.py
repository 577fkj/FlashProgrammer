"""Import programmer records into the application's chips array.

Requires pefile, pywin32, Java 11+, and Jackcess/Jackcess Encrypt with their jars in
artifacts/chip-import. The source applications and databases are never modified.
"""
from pathlib import Path
import base64
import hashlib
import json
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
import zipfile
import zlib

import pefile
from extract_flashrom import extract as extract_flashrom
from normalize_catalogs import normalize
from import_neo_status import definition as status_definition, SOURCE as STATUS_SOURCE

ROOT = Path(__file__).resolve().parents[2]
SOURCE = Path(sys.argv[1]) if len(sys.argv) > 1 else Path("E:/CH341A编程器")
CACHE = ROOT / "artifacts/chip-import"
HERE = Path(__file__).resolve().parent


def rc4(data, key):
    state = list(range(256))
    j = 0
    for i in range(256):
        j = (j + state[i] + key[i % len(key)]) % 256
        state[i], state[j] = state[j], state[i]
    result = bytearray()
    for offset in range(0, len(data), 8192):
        # NeoProgrammer's DCP implementation resets indices, not the permutation, per call.
        i = j = 0
        for value in data[offset:offset + 8192]:
            i = (i + 1) % 256
            j = (j + state[i]) % 256
            state[i], state[j] = state[j], state[i]
            result.append(value ^ state[(state[i] + state[j]) % 256])
    return bytes(result)


def neo_key(exe):
    pe = pefile.PE(data=exe)
    addresses = [0x72D800, 0x72D820, 0x72D840, 0x72D7F0, 0x72D830, 0x72D850,
                 0x72D810, 0x72D870, 0x72D8A0, 0x72D890, 0x72D8B0, 0x72D8C0,
                 0x72D860, 0x72D880]
    encoded = b"".join(pe.get_data(a - 0x400000, 3)[1:] for a in addresses)
    password = rc4(base64.b64decode(encoded, validate=True), hashlib.sha1(b"chiplist.dat").digest())
    return hashlib.sha1(password).digest()


def decode_neo(data, key):
    decoded = rc4(data, key)
    xml = zlib.decompress(decoded[8:])
    assert int.from_bytes(decoded[:8], "little") == len(xml), "Neo decoded size mismatch"
    ET.fromstring(xml)
    return xml


def xml_records(xml):
    records = []
    for family in ET.fromstring(xml):
        for manufacturer in family:
            for chip in manufacturer:
                assert len(chip) == 0, "Unexpected nested chip definition"
                assert not (chip.text or "").strip(), "Unexpected chip definition text"
                records.append(dict(family=family.tag, manufacturer=manufacturer.tag,
                                    model=chip.tag, parameters=dict(chip.attrib)))
    return records


def main():
    CACHE.mkdir(parents=True, exist_ok=True)
    assert rc4(b"Plaintext", b"Key").hex() == "bbf316e8d940af0ad3"
    catalogs = []

    def add(kind, records):
        assert records and all(r["family"] and r["manufacturer"] and r["model"] for r in records)
        body = dict(format=kind, records=records)
        if not any(catalog == body for catalog in catalogs):
            catalogs.append(body)

    neo = SOURCE / "NeoProgrammer_2.2.0.10"
    key = neo_key((neo / "NeoProgrammer.exe").read_bytes())
    for path in sorted(SOURCE.rglob("*")):
        if not path.is_file():
            continue
        if path.name in ("chiplist.xml", "chiplist.xml.bak", "Import.xml"):
            xml = path.read_bytes()
            add("chiplist-xml", xml_records(xml))
        elif path.name in ("chiplist.dat", "chiplist.dat.bak"):
            xml = decode_neo(path.read_bytes(), key)
            add("neo-encrypted-xml", xml_records(xml))

    executables = [(neo / "NeoProgrammer.exe").read_bytes()]
    archive = neo / "chiplist.zip"
    with zipfile.ZipFile(archive) as package:
        for name in package.namelist():
            data = package.read(name)
            if name == "chiplist.dat":
                xml = decode_neo(data, key)
                add("neo-encrypted-xml", xml_records(xml))
            elif name == "Import.xml":
                add("chiplist-xml", xml_records(data))
            elif name == "NeoProgrammer.exe":
                executables.append(data)

    for data in executables:
        pe = pefile.PE(data=data)
        for resource_type in pe.DIRECTORY_ENTRY_RESOURCE.entries:
            if resource_type.id != 10:
                continue
            for entry in resource_type.directory.entries:
                name = str(entry.name)
                if name not in ("STATBITS", "FUSEBITS"):
                    continue
                info = entry.directory.entries[0].data.struct
                raw = pe.get_data(info.OffsetToData, info.Size)
                xml = decode_neo(raw, key)
                records = []
                tree = ET.fromstring(xml)
                groups = [("AVR", "ATMEL", tree)] if name == "FUSEBITS" else [
                    (f.tag, m.tag, m) for f in tree for m in f]
                for family, manufacturer, group in groups:
                    for chip in group:
                        parameters = dict(chip.attrib)
                        parameters["registers"] = {c.tag: c.text or "" for c in chip}
                        records.append(dict(family=family, manufacturer=manufacturer,
                                            model=chip.attrib["name"], parameters=parameters))
                add("neo-" + name.lower(), records)

    family = manufacturer = None
    records = []
    device_list = neo / "devicelist.txt"
    text = device_list.read_text(encoding="utf-8-sig")
    for line in text.splitlines():
        if line.startswith("*****"):
            family = line.strip("* ")
        elif family and line and not line.startswith(" ") and line.endswith(":"):
            manufacturer = line[:-1]
        elif family and manufacturer and line.startswith("    "):
            for model in line.strip().split("; "):
                records.append(dict(family=family, manufacturer=manufacturer, model=model,
                                    parameters={"displayName": model}))
    reported = int(re.search(r"Devices Count: (\d+)", text)[1])
    # The text list omits four SpiStack NAND die entries included in its header count.
    assert len(records) + 4 == reported
    add("neo-device-list", records)

    subprocess.run(["javac", "-encoding", "UTF-8", "-cp", str(CACHE / "*"),
                    "-d", str(CACHE), str(HERE / "DumpAccess.java")], check=True)
    database = SOURCE / "CH347编程器V1.40/login.dat"
    access_json = CACHE / "ch347-access.json"
    subprocess.run(["java", "-cp", str(CACHE) + ";" + str(CACHE / "*"), "DumpAccess",
                    str(database), str(access_json)], check=True)
    tables = json.loads(access_json.read_text(encoding="utf-8"))
    records = [dict(family=c["ChipType"], manufacturer=c["ManufName"], model=c["ChipName"],
                    parameters=c) for c in tables.pop("ChipName")]
    add("jet-access", records)

    subprocess.run([sys.executable, str(HERE / "extract_ch341.py"), str(SOURCE), str(CACHE)],
                   cwd=ROOT, check=True)
    rows = json.loads((CACHE / "ch341-chips.json").read_text(encoding="utf-8"))
    add("skygz-database", [
        dict(family=c["ChipType"], manufacturer=c["Manufacture"], model=c["ChipName"],
             parameters=c) for c in rows])

    compiled = []
    for path in [SOURCE / "flashrom_build_windows_x64/flashrom.exe",
                 SOURCE / "flashrom_build_windows_x64/x32_flashrom/flashrom.exe"]:
        records = extract_flashrom(path)
        compiled.append(records)
        add("flashrom-compiled", records)
    assert compiled[0] == compiled[1], "32/64-bit flashrom catalog mismatch"

    target = ROOT / "chips.json"
    original = target.read_bytes()
    root = json.loads(original)
    root["chips"] = normalize(root["chips"], catalogs)
    from import_neo_features import apply as apply_features
    apply_features(root["chips"])
    status_tree = ET.parse(STATUS_SOURCE).getroot()
    for chip in root["chips"]:
        if chip["bus"] in ("SPI_NOR", "SPI_NAND", "SPI_EEPROM"):
            chip["statusRegisters"] = status_definition(chip, status_tree)
    payload = json.dumps(root, ensure_ascii=False, indent=2) + "\n"
    temporary = target.with_suffix(".json.tmp")
    temporary.write_text(payload, encoding="utf-8", newline="\n")
    assert target.read_bytes() == original, "Catalog changed during extraction"
    temporary.replace(target)
    for catalog in catalogs:
        print(catalog["format"], len(catalog["records"]))
    print("TOTAL", len(catalogs), sum(len(c["records"]) for c in catalogs))


if __name__ == "__main__":
    main()
