"""Minimal DXBC (SM4/SM5) declaration reader for compute kernels.

Reads the SHEX/SHDR chunk and returns the resource declarations plus the few instructions the converter needs:
    decls(dxbc) -> {"major", "minor", "shader_type", "decls": [...], "counter_uavs": {u}, "bufinfo": [(is_uav, reg)]}
Each decl is {"op", "reg", "size", "tok", "rt", "stride"}. Opcode numbers are D3D10_SB_OPCODE_TYPE values.
"""
import struct

OP_BUFINFO, OP_DCL_RESOURCE, OP_DCL_CB, OP_DCL_SAMPLER = 121, 88, 89, 90
OP_DCL_UAV_TYPED, OP_DCL_UAV_RAW, OP_DCL_UAV_STRUCT = 156, 157, 158
OP_DCL_RES_RAW, OP_DCL_RES_STRUCT = 161, 162
OP_IMM_ATOMIC_ALLOC, OP_IMM_ATOMIC_CONSUME = 178, 179
OPERAND_RESOURCE, OPERAND_UAV = 7, 30
OP_CUSTOMDATA = 0x35


def container_chunk(dxbc, tags=(b"SHEX", b"SHDR")):
    count = struct.unpack_from("<I", dxbc, 28)[0]
    for off in struct.unpack_from("<%dI" % count, dxbc, 32):
        if dxbc[off:off + 4] in tags:
            size = struct.unpack_from("<I", dxbc, off + 4)[0]
            return dxbc[off + 8:off + 8 + size]
    raise ValueError("no SHEX/SHDR chunk")


def parse_operand(toks, i):
    """-> (operand type, [first index values], next position). Relative indices are not followed (value None)."""
    t = toks[i]
    i += 1
    otype = (t >> 12) & 0xFF
    ncomp = t & 3
    ext = t >> 31
    while ext:
        ext = toks[i] >> 31
        i += 1
    if otype == 4:                      # immediate32: 1 or 4 values
        i += 4 if ncomp == 2 else 1
    elif otype == 5:                    # immediate64
        i += 8 if ncomp == 2 else 2
    dims = (t >> 20) & 3
    idx = []
    for d in range(dims):
        rep = (t >> (22 + 3 * d)) & 7
        if rep == 0:                    # immediate32
            idx.append(toks[i]); i += 1
        elif rep == 1:                  # immediate64
            idx.append(toks[i]); i += 2
        else:                           # relative (+ optional immediate): the register operand follows
            base = None
            if rep in (3, 4):
                base = toks[i]; i += 2 if rep == 4 else 1
            _, _, i = parse_operand(toks, i)
            idx.append(base)
    return otype, idx, i


def decls(dxbc):
    chunk = container_chunk(dxbc)
    version, = struct.unpack_from("<I", chunk, 0)
    toks = struct.unpack_from("<%dI" % (len(chunk) // 4), chunk, 0)
    out = {"major": (version >> 4) & 0xF, "minor": version & 0xF, "shader_type": version >> 16,
           "decls": [], "counter_uavs": set(), "bufinfo": []}
    i = 2
    while i < len(toks):
        tok = toks[i]
        op, length = tok & 0x7FF, (tok >> 24) & 0x7F
        if op == OP_CUSTOMDATA:
            length = toks[i + 1]
        if length == 0:
            break
        j = i + 1
        while toks[j - 1] >> 31 and j < i + length:  # extended opcode tokens
            j += 1
        if op in (OP_DCL_RESOURCE, OP_DCL_CB, OP_DCL_SAMPLER, OP_DCL_UAV_TYPED, OP_DCL_UAV_RAW, OP_DCL_UAV_STRUCT,
                  OP_DCL_RES_RAW, OP_DCL_RES_STRUCT):
            _, idx, k = parse_operand(toks, j)
            d = {"op": op, "reg": idx[0] if idx else 0, "size": idx[1] if len(idx) > 1 else 0, "tok": tok,
                 "rt": 0, "stride": 0}
            if op in (OP_DCL_RESOURCE, OP_DCL_UAV_TYPED):
                d["rt"] = toks[k]
            elif op in (OP_DCL_RES_STRUCT, OP_DCL_UAV_STRUCT):
                d["stride"] = d["rt"] = toks[k]
            out["decls"].append(d)
        elif op in (OP_IMM_ATOMIC_ALLOC, OP_IMM_ATOMIC_CONSUME):
            _, _, k = parse_operand(toks, j)          # dst
            t2, idx, _ = parse_operand(toks, k)       # the u register
            if t2 == OPERAND_UAV and idx:
                out["counter_uavs"].add(idx[0])
        elif op == OP_BUFINFO:
            _, _, k = parse_operand(toks, j)          # dst
            t2, idx, _ = parse_operand(toks, k)
            if t2 in (OPERAND_RESOURCE, OPERAND_UAV) and idx:
                out["bufinfo"].append((t2 == OPERAND_UAV, idx[0]))
        i += length
    return out
