"""Import NeoProgrammer register descriptions without changing programming profiles."""
from pathlib import Path
import json
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
SOURCE = Path(__file__).with_name("NeoProgrammer.StatBits.xml")
READS = {0: ["05"], 1: ["05"], 2: ["05", "35"], 3: ["05", "35", "15"],
         4: ["05", "35", "15"], 5: ["05", "A1"], 6: ["05", "15", "2B"],
         7: ["05", "05"], 8: ["05", "35"], 10: ["0FA0", "0FB0", "0FC0"]}
WRITES = {0: [("01", [0])], 1: [("01", [0])], 2: [("01", [0, 1])],
          3: [("01", [0, 1]), ("11", [2])], 4: [("01", [0]), ("31", [1]), ("11", [2])],
          5: [("01", [0]), ("F1", [1])], 6: [("01", [0, 1]), ("2F", [2])],
          7: [("01", [0]), ("31", [1])], 8: [("01", [0]), ("31", [1])],
          10: [("1FA0", [0]), ("1FB0", [1]), ("1FC0", [2])]}


def normalize(text):
    return re.sub("[^A-Z0-9]", "", text.upper())


def definition(chip, tree):
    if chip.get("norStatusEditor"):
        registers = []
        for register in chip["norStatusEditor"]["registers"]:
            bits = [""] * 8
            for field in register["fields"]:
                positions = [bit for bit in range(8) if int(field["mask"], 16) & (1 << bit)]
                for offset, bit in enumerate(positions):
                    name = field["name"]
                    if len(positions) > 1:
                        match = re.fullmatch(r"(.*)\[\d+:(\d+)\](.*)", name)
                        assert match is not None
                        name = f"{match[1]}{int(match[2]) + offset}{match[3]}"
                    bits[bit] = name
            registers.append(dict(index=register["index"], name=register["name"],
                                  readCommand=register["readOpcode"], readLength=1, readByteIndex=0, bits=bits,
                                  **{key: register[key] for key in ("readOnlyMask", "editableMask", "oneTimeMask")}))
        return dict(source="Datasheet", model=chip["model"], match="model", regtype=3 if len(registers) == 3 else 2,
                    registers=registers, writeCommands=[dict(command=chip["norStatusEditor"]["writeOpcode"], registers=[0, 1])],
                    protocol=chip["norStatusEditor"]["strategy"])
    if chip.get("statusRegisters", {}).get("source") in ("Datasheet", "Catalog review"):
        return chip["statusRegisters"]
    nand = chip["bus"] == "SPI_NAND"
    if chip["bus"] == "SPI_EEPROM":
        records = list(tree.find("EEPROM/EEP95"))
        node = next((n for n in records[1:] if normalize(chip["model"]).startswith(normalize(n.get("name")))), None)
        match = "model" if node is not None else "default"
        node = node if node is not None else records[0]
        regtype = 0
    else:
        group = next((m for m in tree.find("FLASH25") if normalize(m.tag) == normalize(chip["manufacturer"])), None)
        ids = {m["value"].upper() for m in chip["idMatch"] if set(m["mask"].upper()) == {"F"}}
        candidates = [n for n in group if n.get("signature") in ids and (n.get("Regtype") == "10") == nand] if group is not None else []
        node = next((n for n in candidates if normalize(n.get("name")) == normalize(chip["model"])), None)
        node = node if node is not None else next(iter(candidates), None)
        match = "id"
        if node is None:
            node = next((n for n in group if n.get("name") == "default"), None) if group is not None and not nand else None
            match = "manufacturer-default" if node is not None else "default"
        if node is None:
            node = tree.find("FLASH25/DEFAULT")[int(nand)]
        regtype = int(node.get("Regtype"))
    registers = []
    for index, child in enumerate(node):
        bits = (child.text or "").split(",")
        assert len(bits) <= 8
        bits += [""] * (8 - len(bits))
        if index > 0 and not any(bits):
            continue
        assert index < len(READS[regtype])
        registers.append(dict(index=index, name=f"SR{index + 1}", readCommand=READS[regtype][index],
                              readLength=2 if regtype == 7 else 1,
                              readByteIndex=index if regtype == 7 else 0, bits=bits))
        if chip["bus"] == "SPI_NOR":
            editable = sum(1 << bit for bit, name in enumerate(bits) if name in ("BP0", "BP1", "BP2", "BP3", "BP4", "CMP"))
            otp = sum(1 << bit for bit, name in enumerate(bits) if name in ("OTP", "LB", "LB0", "LB1", "LB2", "LB3"))
            registers[-1].update(readOnlyMask=f"{255 ^ (editable | otp):02X}", editableMask=f"{editable:02X}", oneTimeMask=f"{otp:02X}")
    result = dict(source="NeoProgrammer 2.2.0.10", model=node.get("name"), match=match, regtype=regtype,
                  registers=registers, writeCommands=[dict(command=command, registers=indices) for command, indices in WRITES[regtype]])
    if chip["bus"] == "SPI_NOR":
        result["protocol"] = chip.get("norStatusEditor", {}).get("strategy", "catalog-status-v1")
    return result


def main():
    path = ROOT / "chips.json"
    original = path.read_bytes()
    root = json.loads(original)
    tree = ET.parse(SOURCE).getroot()
    count = 0
    for chip in root["chips"]:
        if chip["bus"] in ("SPI_NOR", "SPI_NAND", "SPI_EEPROM"):
            chip["statusRegisters"] = definition(chip, tree)
            count += 1
    assert count > 0 and path.read_bytes() == original
    path.write_text(json.dumps(root, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print("Imported register definitions:", count)


if __name__ == "__main__":
    main()
