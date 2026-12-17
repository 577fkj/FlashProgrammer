"""Import model-specific NeoProgrammer controller and I2C options."""
import json
from pathlib import Path
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent


def apply(chips):
    source = ET.parse(HERE / "NeoProgrammer.ChipList.xml").getroot()
    fuses = ET.parse(HERE / "NeoProgrammer.FuseBits.xml").getroot()
    avr = {c.tag: c for group in source.find("AVR") for c in group}
    for chip in chips:
        bus, model = chip["bus"], chip["model"]
        features = {}
        if bus in ("I2C_EEPROM", "I2C_SPD") and ("i2cRead" in chip or "profile" in chip):
            features["i2c"] = dict(byteReadWrite=True,
                                   address=chip.get("i2cRead", {}).get("controlByteAddressBits", 0) == 0)
        if bus == "I2C_SPD" and model in ("AT34C04", "M34E02", "M34E04"):
            features["i2c"] = dict(byteReadWrite=False, address=False, protection="spd-reversible")
        if bus == "AVR" and model in avr and model != "AVR_Locked":
            entry = avr[model]
            ids = {m["value"] for m in chip["idMatch"]}
            if entry.get("id", "").upper() in ids:
                definition = next((f for f in fuses if f.get("name") == model and f.get("signature", "").upper() in ids), None)
                registers = []
                if definition is not None:
                    for name in ("low", "high", "ext", "lock"):
                        bits = (definition.findtext(name) or "").split(",")
                        bits += [""] * (8 - len(bits))
                        if any(bits):
                            registers.append(dict(name=name, bits=bits, writable=name != "lock"))
                features["avr"] = dict(eepromBytes=int(entry.get("sizeep", "0")),
                    eepromPageBytes=int(entry.get("pageep", "1")), clockHz=[468750, 937500, 1875000], registers=registers)
                if "avr" in chip.get("features", {}) and any(s["kind"] == "datasheet" for s in chip.get("source", [])):
                    features["avr"] = chip["features"]["avr"]
        if bus == "MCU" and model in ("N76E003", "N76E616", "N76E885"):
            config_bits = [
                ["", "LOCK", "PWM", "", "OCD", "RST", "", "BOOT"],
                ["LDSIZE0", "LDSIZE1", "LDSIZE2", "", "", "", "", ""],
                ["", "", "BOIAP", "BORST", "BOV0", "BOV1", "BOV2" if model == "N76E885" else "", "BOD"],
                [""] * 8,
                ["", "", "", "", "WDT0", "WDT1", "WDT2", "WDT3"]]
            features["mcu"] = dict(strategy="n76e-icp", codeBytes=chip["geometry"]["capacityBytes"],
                pageBytes=chip["geometry"]["pageBytes"], ldromSizes=[0, 1024, 2048, 3072, 4096], configBytes=5,
                registers=[dict(name=f"CONFIG{i}", bits=bits, writable=any(bits)) for i, bits in enumerate(config_bits)])
        if features:
            chip["features"] = features
        else:
            chip.pop("features", None)
    return chips


if __name__ == "__main__":
    path = HERE.parents[1] / "chips.json"
    root = json.loads(path.read_text(encoding="utf-8"))
    apply(root["chips"])
    path.write_text(json.dumps(root, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
