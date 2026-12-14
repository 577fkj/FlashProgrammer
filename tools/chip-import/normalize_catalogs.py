"""Convert extracted programmer records into the application's chip fields."""
import re
from decimal import Decimal, InvalidOperation


def text(parameters, *fields):
    return next((str(parameters[field]) for field in fields
                 if isinstance(parameters.get(field), (str, int, float))), "")


def number(parameters, *fields):
    try:
        return int(text(parameters, *fields))
    except ValueError:
        return 0


def i2c_read(bus, address_type, capacity, model):
    if (bus != "I2C_EEPROM" or not 16 <= capacity <= 65536 or capacity & (capacity - 1)
            or "515" in model or not any(family in model.upper() for family in ("24C", "24LC", "24FC", "24AA"))):
        return None
    banks = {("2", 512): 1, ("3", 1024): 2, ("4", 2048): 3}.get((address_type, capacity), 0)
    if not banks and not (address_type == "1" and capacity <= 256 or address_type == "5" and capacity >= 4096):
        return None
    pins = 0 if capacity == 16 and model.lstrip("_").upper() in ("24C00", "24AA00", "24LC00") else 3 - banks
    return dict(baseAddress7Bit=0x50, wordAddressBytes=2 if address_type == "5" else 1,
                wordAddressBits=8 if banks else capacity.bit_length() - 1,
                bankAddressBits=banks, pinAddressBits=pins, writeCompletion="ack-poll",
                writeCycleTimeoutMs=10, bankBitsLow=True)


def bus_name(format_name, family, parameters):
    if family == "I2C" and text(parameters, "adapt") == "adap93C":
        return "MICROWIRE"
    if format_name == "skygz-database":
        return "SPI_NOR" if family == "0" else "I2C_EEPROM"
    if format_name == "flashrom-compiled":
        return {"SPI": "SPI_NOR", "6": "LPC_FWH"}.get(family, family)
    if family == "SPI":
        return {"95": "SPI_EEPROM", "45": "SPI_DATAFLASH"}.get(text(parameters, "spicmd"), "SPI_NOR")
    if family == "FLASH25":
        return "SPI_NAND" if text(parameters, "Regtype") == "10" else "SPI_NOR"
    return {
        "SPI Flash NOR": "SPI_NOR", "25 FLASH": "SPI_NOR", "SPI Flash NAND": "SPI_NAND",
        "I2C": "I2C_EEPROM", "I2C 24 EEPROM": "I2C_EEPROM", "24 EEPROM": "I2C_EEPROM",
        "Microwire": "MICROWIRE", "MW": "MICROWIRE", "MICROWIRE EEPROM": "MICROWIRE", "93 EEPROM": "MICROWIRE",
        "SPI EEPROM": "SPI_EEPROM", "EEPROM": "SPI_EEPROM", "25 EEPROM": "SPI_EEPROM", "95 EEPROM": "SPI_EEPROM",
        "SPI_F-RAM": "SPI_FRAM", "SPI FRAM": "SPI_FRAM", "I2C_F-RAM": "I2C_FRAM", "I2C 24 FRAM": "I2C_FRAM",
        "SPI_DATA_45": "SPI_DATAFLASH", "SPI DATA Flash 45": "SPI_DATAFLASH", "45 EEPROM": "SPI_DATAFLASH",
        "I2C SPD EEPROM": "I2C_SPD", "SPI EC": "SPI_EC", "SPI Serial NOR + Serial NAND": "SPI_STACK",
    }.get(family, family)


def normalize(chips, catalogs):
    result = {(chip["bus"], chip["model"].strip().upper()): chip for chip in chips
              if "profile" in chip or any(source["kind"] == "datasheet" for source in chip.get("source", []))}
    existing = {(chip["bus"], chip["model"].strip().upper()): chip["key"] for chip in chips}
    keys = {chip["key"] for chip in chips}
    ordered = sorted(catalogs, key=lambda catalog: catalog["format"] in ("neo-fusebits", "neo-statbits", "neo-device-list"))
    for catalog in ordered:
        format_name = catalog["format"]
        for record in catalog["records"]:
            model, family, parameters = record["model"], record["family"], record["parameters"]
            if format_name == "neo-statbits" and model.lower().startswith("default"):
                continue
            if format_name == "neo-device-list":
                model = re.split(r"[\[(]", model)[0].rstrip(" *")
            bus = bus_name(format_name, family, parameters)
            identity = bus, model.strip().upper()
            if identity == ("PROG", "OPAQUE FLASH CHIP"):
                continue
            if identity not in result and any(chip["model"].strip().upper() == identity[1]
                    and chip["bus"] != bus and any(source["kind"] == "datasheet" for source in chip.get("source", []))
                    for chip in result.values()):
                continue
            capacity = number(parameters, "capacityBytes", "size", "Capacity", "Size")
            protocol = i2c_read(bus, text(parameters, "addrtype"), capacity, model)
            previous = result.get(identity)
            if previous and ("profile" in previous or "i2cRead" in previous or protocol is None
                             or any(source["kind"] == "datasheet" for source in previous.get("source", []))):
                continue
            identifier = text(parameters, "id", "signature", "ChipID").upper()
            if format_name == "skygz-database" and family == "0":
                identifier = "".join(f"{number(parameters, field):02X}" for field in ("ManufactureID", "TypeID", "CapacityID"))
            if format_name == "flashrom-compiled":
                identifier = f'{number(parameters, "manufacturerId"):02X}{number(parameters, "modelId"):04X}'
            if not re.fullmatch(r"(?:[0-9A-F]{2}){1,16}", identifier) or set(identifier) in ({"0"}, {"F"}):
                identifier = ""
            voltage = number(parameters, "Voltage")
            try:
                if text(parameters, "vcc"):
                    voltage = int(Decimal(text(parameters, "vcc")) * 1000)
            except InvalidOperation:
                pass
            if "voltageMv" in parameters:
                voltage = number(parameters["voltageMv"], "min")
            key = existing.get(identity)
            if key is None:
                base = re.sub(r"[^a-z0-9]+", "-", f"{bus}-{model}".lower()).strip("-")[:72]
                key, suffix = base, 2
                while key in keys:
                    key, suffix = f"{base}-{suffix}", suffix + 1
                keys.add(key)
            chip = dict(key=key, manufacturer=record["manufacturer"], model=model, bus=bus,
                        idMatch=[dict(value=identifier, mask="FF" * (len(identifier) // 2))] if identifier else [],
                        geometry=dict(capacityBytes=capacity, pageBytes=number(parameters, "pageBytes", "page", "PageSize")),
                        voltageMv=dict(selected=voltage), clockHz=100000 if protocol else
                        468750 if bus == "SPI_NOR" and 0 < capacity <= 16777216 else 0)
            if protocol:
                chip["i2cRead"] = protocol
            result[identity] = chip
    return list(result.values())
