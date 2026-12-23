#!/usr/bin/env python3
"""Convert the D3D11 ComputeShader objects (class 72) of a converted Unity 6 data folder to Metal.

game-porter converts graphics shaders only; without this step every compute shader (water simulation, light
propagation, SSAO, blurs, ...) fails at runtime with "Kernel index (0) out of range".

    python3 compute_port.py <Data folder> [--check] [--report report.json]

For every serialized file in the folder that holds ComputeShader objects, each D3D11 variant is translated kernel by
kernel with Unity's HLSLcc (the translator game-porter built) and written back as the Metal variant. Unity strips the
D3D reflection chunk from shipped DXBC, so one is rebuilt from the kernel's own resource lists and constant-buffer
tables, as game-porter does for graphics shaders.

Unity writes each constant at the offset recorded in the shader's constant-buffer table. HLSLcc's Metal struct drops the
unused members and packs the rest by Metal's rules, so the Windows (D3D) offsets in that table no longer match: every
table is rewritten with the offsets the Metal struct really has, as Unity's own Mac compiler records them. With the
Windows offsets the kernels read other variables' bytes (a sample count read from inside a camera matrix), which gives
black lighting and loops long enough to hang the GPU. Loops whose bound is not a literal also get an iteration cap.

The Metal kernel blob format (header 0xDEADCAFE, version 2, size 20, thread-group x/y/z, flags 1, then MSL source)
was checked against the compute shaders of a Unity 6000.0 Mac build.

The RdefBuilder and the structure of the kernel conversion follow grovebit/Schedule-I-macport tools/py (MIT).
"""
import argparse
import json
import os
import re
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
sys.path.insert(0, str(HERE))
import dxbc_decls as dd  # noqa: E402

COMPUTE = 72
RENDERER_D3D11, RENDERER_METAL = 2, 16
METAL_MAGIC, METAL_VERSION, METAL_HEADER_SIZE, METAL_FLAGS = 0xDEADCAFE, 2, 20, 1
HLSLCC_FLAGS = "30000"  # TRANSLATE_MATRICES | REMOVE_UNUSED_GLOBALS
# Iterations one thread may run across all of a kernel's variable-bound loops. Far above real sample, ray and blur
# counts, low enough that a wrong bound ends the dispatch instead of hanging the GPU.
LOOP_BUDGET = 65536
# MSL size and alignment in bytes. A 3-component vector takes the room of 4; the packed_ form does not.
MSL_TYPES = {"%s%s" % (t, n): (4 * w, 4 * w) for t in ("float", "int", "uint") for n, w in (("", 1), ("2", 2), ("3", 4), ("4", 4))}
MSL_TYPES.update({"packed_%s3" % t: (12, 4) for t in ("float", "int", "uint")})
UNITY_PARAM_TO_SVT = {0: 3, 1: 2, 2: 1, 5: 19}  # float, int, bool, uint -> D3D_SHADER_VARIABLE_TYPE

# D3D_SHADER_INPUT_TYPE / class / type values
SIT_CBUFFER, SIT_TEXTURE, SIT_SAMPLER, SIT_UAV_RWTYPED, SIT_STRUCTURED = 0, 2, 3, 4, 5
SIT_UAV_RWSTRUCTURED, SIT_BYTEADDRESS, SIT_UAV_RWBYTEADDRESS, SIT_UAV_RWSTRUCTURED_WITH_COUNTER = 6, 7, 8, 11
SVC_SCALAR, SVC_VECTOR, SVC_MATRIX_COLUMNS, SVC_STRUCT = 0, 1, 3, 5
SVT_VOID, SVT_INT, SVT_FLOAT = 0, 2, 3
DXBC_DIM_TO_SRV = {1: 1, 2: 2, 3: 4, 4: 6, 5: 8, 6: 9, 7: 3, 8: 5, 9: 7, 10: 10, 11: 11, 12: 11}
INLINE_FILTER = {0: "Point", 1: "Linear", 2: "Trilinear"}
INLINE_WRAP = {0: "Repeat", 1: "Clamp", 2: "Mirror", 3: "MirrorOnce"}


class ConvertError(Exception):
    pass


# ---------------------------------------------------------------- DXBC container
def dxbc_split(dxbc):
    count = struct.unpack_from("<I", dxbc, 28)[0]
    chunks = []
    for o in struct.unpack_from("<%dI" % count, dxbc, 32):
        size = struct.unpack_from("<I", dxbc, o + 4)[0]
        chunks.append((dxbc[o:o + 4], dxbc[o + 8:o + 8 + size]))
    return dxbc[4:20], chunks


def dxbc_join(hash16, chunks):
    count = len(chunks)
    off = 32 + 4 * count
    offsets, body = [], bytearray()
    for tag, data in chunks:
        offsets.append(off + len(body))
        body += tag + struct.pack("<I", len(data)) + data
        while len(body) % 4:
            body.append(0)
    total = off + len(body)
    return bytes(b"DXBC" + hash16 + struct.pack("<III", 1, total, count) + struct.pack("<%dI" % count, *offsets) + body)


# ---------------------------------------------------------------- RDEF synthesis (SM5, as read by HLSLcc reflect.cpp)
class RdefBuilder:
    def __init__(self, major, minor, prog_type):
        self.major, self.minor, self.prog_type = major, minor, prog_type
        self.resources, self.cbuffers = [], []

    def add_resource(self, name, rtype, ret, dim, nsamples, bind, count=1, flags=0):
        self.resources.append((name, rtype, ret, dim, nsamples, bind, count, flags))

    def add_cbuffer(self, name, size, variables, cbtype=0):
        self.cbuffers.append((name, size, cbtype, variables))

    def build(self):
        strings, str_off = bytearray(), {}

        def s(x):
            if x not in str_off:
                str_off[x] = len(strings)
                strings.extend(x.encode() + b"\0")
            return str_off[x]

        types, members = [], []

        def add_type(t):
            idx = len(types)
            types.append(None)
            mem_idx = None
            if t.get("members"):
                mem_idx = len(members)
                members.extend([None] * len(t["members"]))
                for j, m in enumerate(t["members"]):
                    members[mem_idx + j] = (m["name"], add_type(m["type"]), m["offset"])
            types[idx] = (t["cls"], t["vt"], t["rows"], t["cols"], t["elements"], len(t.get("members") or ()), mem_idx)
            return idx

        cb_vars = [[(v["name"], v["offset"], v["size"], add_type(v["type"])) for v in vs] for _, _, _, vs in self.cbuffers]
        header_size = 60
        res_off = header_size
        cb_off = res_off + 32 * len(self.resources)
        var_off = cb_off + 24 * len(self.cbuffers)
        nvars = sum(len(v) for v in cb_vars)
        var_size = 40 if self.major >= 5 else 24
        type_off = var_off + var_size * nvars
        mem_off = type_off + 36 * len(types)
        str_base = mem_off + 12 * len(members)
        shader_kind = {0: 0xFFFF, 1: 0xFFFE, 2: 0x4753, 3: 0x4853, 4: 0x4453, 5: 0x4353}.get(self.prog_type, 0xFFFE)
        out = bytearray()
        out += struct.pack("<7I", len(self.cbuffers), cb_off if self.cbuffers else 0, len(self.resources),
                           res_off if self.resources else 0, (shader_kind << 16) | (self.major << 8) | self.minor,
                           0x100, str_base + s("compute-port RDEF"))
        out += b"RD11" + struct.pack("<7I", 60, 24, 32, 40, 36, 12, 0)
        for (name, rtype, ret, dim, ns, bind, count, flags) in self.resources:
            out += struct.pack("<8I", str_base + s(name), rtype, ret, dim, ns & 0xFFFFFFFF, bind, count, flags)
        vi = 0
        for (name, size, cbtype, _), vars_ in zip(self.cbuffers, cb_vars):
            out += struct.pack("<6I", str_base + s(name), len(vars_), var_off + var_size * vi if vars_ else 0, size, 0, cbtype)
            vi += len(vars_)
        for vars_ in cb_vars:
            for (vname, voff, vsize, tidx) in vars_:
                out += struct.pack("<6I", str_base + s(vname), voff, vsize, 2, type_off + 36 * tidx, 0)
                if var_size == 40:
                    out += struct.pack("<4I", 0xFFFFFFFF, 0, 0xFFFFFFFF, 0)
        for (cls, vt, rows, cols, elements, nmem, mem_idx) in types:
            out += struct.pack("<6H", cls, vt, rows, cols, elements, nmem)
            out += struct.pack("<I", mem_off + 12 * mem_idx if nmem else 0) + struct.pack("<5I", 0, 0, 0, 0, 0)
        for (mname, tidx, moff) in members:
            out += struct.pack("<3I", str_base + s(mname), type_off + 36 * tidx, moff)
        out += strings
        while len(out) % 4:
            out.append(0)
        return bytes(out)


def param_type(p):
    """RDEF type and byte size of a ComputeShader constant-buffer parameter."""
    vt = UNITY_PARAM_TO_SVT.get(p["type"], SVT_FLOAT)
    rows, cols, arr = p["rowCount"], p["colCount"], p["arraySize"]
    if rows > 1:  # matrix, column-major: one 16-byte register per column
        t = dict(cls=SVC_MATRIX_COLUMNS, vt=vt, rows=rows, cols=cols, elements=arr)
        size = 16 * cols * arr if arr else 16 * (cols - 1) + 4 * rows
    else:
        t = dict(cls=SVC_SCALAR if cols == 1 else SVC_VECTOR, vt=vt, rows=1, cols=cols, elements=arr)
        elem = 4 * cols
        size = 16 * (arr - 1) + elem if arr else elem
    return t, size


def inline_sampler_name(state):
    """A sampler name HLSLcc's EmitInlineSampler turns back into the same constexpr sampler state."""
    filt = INLINE_FILTER.get(state & 3, "Linear")
    wu, wv, ww = (state >> 2) & 3, (state >> 4) & 3, (state >> 6) & 3
    wrap = INLINE_WRAP[wu] if wu == wv == ww else "%sU_%sV_%sW" % (INLINE_WRAP[wu], INLINE_WRAP[wv], INLINE_WRAP[ww])
    return "sampler_%s%s%s" % (filt, wrap, "Compare" if state & 0x100 else "")


def build_rdef(dec, uv, all_cbs):
    rb = RdefBuilder(dec["major"], dec["minor"], dec["shader_type"])
    cb_defs = {}
    for i, b in enumerate(uv["cbs"]):
        idx = uv["cbVariantIndices"][i] if i < len(uv["cbVariantIndices"]) else -1
        if 0 <= idx < len(all_cbs):
            cb_defs[b["name"]] = all_cbs[idx]
    cbs = {b["bindPoint"]: b["name"] for b in uv["cbs"]}
    tex = {b["bindPoint"]: b for b in uv["textures"]}
    inb = {b["bindPoint"]: b for b in uv["inBuffers"]}
    outb = {b["bindPoint"]: b for b in uv["outBuffers"]}
    owner = {}
    for t in uv["textures"]:
        if t["samplerBindPoint"] >= 0:
            owner.setdefault(t["samplerBindPoint"], t["name"])
    builtin = {s["bindPoint"]: s["sampler"] for s in uv["builtinSamplers"]}
    used, seen = set(), set()
    for d in dec["decls"]:
        op, reg = d["op"], d["reg"]
        if (op, reg) in seen:
            continue
        seen.add((op, reg))
        if op == dd.OP_DCL_CB:
            name = cbs.get(reg)
            if name is None:
                raise ConvertError("no cbuffer for cb%d" % reg)
            cdef = cb_defs.get(name)
            size, variables = 16 * d["size"], []
            if cdef is not None:
                size = max(size, cdef["byteSize"])
                for p in cdef["params"]:
                    t, sz = param_type(p)
                    variables.append(dict(name=p["name"], offset=p["offset"], size=sz, type=t))
                variables.sort(key=lambda v: v["offset"])
            rb.add_resource(name, SIT_CBUFFER, 0, 0, 0, reg)
            rb.add_cbuffer(name, size, variables)
        elif op == dd.OP_DCL_SAMPLER:
            mode = (d["tok"] >> 11) & 0xF
            if reg in owner:
                name = "sampler" + owner[reg]
            elif reg in builtin:
                name = inline_sampler_name(builtin[reg])
                if name in used:
                    name += "_s%d" % reg
            else:
                raise ConvertError("no name for sampler s%d" % reg)
            used.add(name)
            rb.add_resource(name, SIT_SAMPLER, 0, 0, 0, reg, 1, 2 if mode == 1 else 0)
        elif op == dd.OP_DCL_RESOURCE:
            dim = (d["tok"] >> 11) & 0x1F
            b = tex.get(reg) or inb.get(reg)
            if b is None:
                raise ConvertError("no name for t%d" % reg)
            nsamples = (d["tok"] >> 16) & 0x7F
            rb.add_resource(b["name"], SIT_TEXTURE, d["rt"] & 0xF, DXBC_DIM_TO_SRV.get(dim, 4),
                            nsamples if dim in (4, 9) else 0xFFFFFFFF, reg, 1, 0xC)
        elif op in (dd.OP_DCL_RES_RAW, dd.OP_DCL_RES_STRUCT):
            b = inb.get(reg) or tex.get(reg)
            if b is None:
                raise ConvertError("no name for buffer t%d" % reg)
            if op == dd.OP_DCL_RES_STRUCT:
                stride = d["stride"]
                rb.add_resource(b["name"], SIT_STRUCTURED, 6, 1, stride, reg)
                elem = dict(cls=SVC_SCALAR, vt=SVT_INT, rows=1, cols=1, elements=stride // 4 if stride > 4 else 0)
                rb.add_cbuffer(b["name"], stride, [dict(name="$Element", offset=0, size=stride, type=elem)], 3)
            else:
                rb.add_resource(b["name"], SIT_BYTEADDRESS, 6, 1, 0, reg)
        elif op in (dd.OP_DCL_UAV_TYPED, dd.OP_DCL_UAV_RAW, dd.OP_DCL_UAV_STRUCT):
            b = outb.get(reg)
            if b is None:
                raise ConvertError("no name for u%d" % reg)
            if op == dd.OP_DCL_UAV_STRUCT:
                stride = d["stride"]
                kind = SIT_UAV_RWSTRUCTURED_WITH_COUNTER if reg in dec["counter_uavs"] else SIT_UAV_RWSTRUCTURED
                rb.add_resource(b["name"], kind, 6, 1, stride, reg)
                elem = dict(cls=SVC_SCALAR, vt=SVT_INT, rows=1, cols=1, elements=stride // 4 if stride > 4 else 0)
                rb.add_cbuffer(b["name"], stride, [dict(name="$Element", offset=0, size=stride, type=elem)], 3)
            elif op == dd.OP_DCL_UAV_RAW:
                rb.add_resource(b["name"], SIT_UAV_RWBYTEADDRESS, 6, 1, 0, reg)
            else:
                dim = (d["tok"] >> 11) & 0x1F
                rb.add_resource(b["name"], SIT_UAV_RWTYPED, d["rt"] & 0xF, DXBC_DIM_TO_SRV.get(dim, 4), 0, reg)
    return rb.build()


# ---------------------------------------------------------------- translation
def run_hlslcc(hlslcc, dxbc, tmp):
    src, out = os.path.join(tmp, "k.dxbc"), os.path.join(tmp, "k.metal")
    with open(src, "wb") as f:
        f.write(dxbc)
    run = subprocess.run([hlslcc, src, out, HLSLCC_FLAGS], capture_output=True, text=True)
    errors = [l for l in run.stderr.splitlines() if l.startswith(("#error", "#fail"))]
    if run.returncode != 0 or errors:
        raise ConvertError("HLSLcc: " + " | ".join(errors)[:300])
    binds = {"cb": {}, "tex": {}, "buf": {}}
    for line in run.stderr.splitlines():
        p = line.split()
        if line.startswith("#bind cbuffer-slot"):
            binds["cb"][p[2]] = int(p[3])
        elif line.startswith("#bind texture"):
            kv = dict(x.split("=") for x in p[3:] if "=" in x)
            binds["tex"][p[2]] = (int(kv["tex"]), int(kv["sampler"]))
        elif line.startswith("#bind buffer"):
            binds["buf"][p[2]] = int(p[3])
    with open(out) as f:
        src = f.read()
    # Unity's own Metal output has no fma fallback (Apple GPUs have fma); game-porter drops it from graphics shaders too
    return src.replace("\n#if !(__HAVE_FMA__)\n#define fma(a,b,c) ((a) * (b) + (c))\n#endif\n\n", "\n"), binds


def msl_layout(src, name):
    """Member offsets and size of the Metal struct that backs constant buffer `name`."""
    m = re.search(r"^struct %s_Type\s*\{(.*?)^\};" % re.escape(name), src, re.S | re.M)
    if not m:
        raise ConvertError("no Metal struct for constant buffer %s" % name)
    offsets, end, struct_align = {}, 0, 1
    for line in filter(None, (l.strip() for l in m.group(1).splitlines())):
        d = re.fullmatch(r"(\w+)\s+(\w+)(?:\[(\d+)\])?;", line)
        if not d or d.group(1) not in MSL_TYPES:
            raise ConvertError("unknown member in %s: %s" % (name, line))
        size, align = MSL_TYPES[d.group(1)]
        if d.group(3) and size != 16:
            raise ConvertError("array of %s in %s: Unity's element stride is unverified" % (d.group(1), name))
        end = (end + align - 1) // align * align
        offsets[re.sub(r"^hlslcc_mtx\dx\d", "", d.group(2))] = end
        end += size * int(d.group(3) or 1)
        struct_align = max(struct_align, align)
    return offsets, (end + struct_align - 1) // struct_align * struct_align


def metal_cbuffer(table, name, layout):
    """The constant-buffer table Unity needs for a Metal struct with this layout."""
    offsets, size = layout
    params = [dict(p, type=1 if p["type"] == 2 else p["type"], offset=offsets[p["name"]])
              for p in table["params"] if p["name"] in offsets]
    missing = set(offsets) - {p["name"] for p in params}
    if missing:
        raise ConvertError("Unity would never write %s of %s" % (", ".join(sorted(missing)), name))
    return dict(table, name=name, byteSize=size, params=params)


def guard_loops(src):
    """Caps the iterations of every loop whose exit is not a comparison with a literal."""
    if re.search(r"\bfor\s*\(|\bdo\s*\{", src) or len(re.findall(r"\bwhile\b", src)) != src.count("while(true){"):
        raise ConvertError("unexpected loop form")
    literal = re.compile(r"\s*(\w+(?:\.\w+)?) = [\w.]+(?:>=|<=|<|>|==)(?:0x[0-9a-fA-F]+|\d+)u?;\s*if\(\1\)\{break;\}")
    parts = src.split("while(true){")
    guarded = 0
    for i in range(1, len(parts)):
        if not literal.match(parts[i]):
            parts[i] = "\n        if(macport_iterations++ >= %du){break;}" % LOOP_BUDGET + parts[i]
            guarded += 1
    if not guarded:
        return src
    src = "while(true){".join(parts)
    kernel = src.find("\nkernel void ")
    body = src.find("\n{\n", kernel)
    if kernel < 0 or body < 0 or "macport_iterations++" in src[:body]:
        raise ConvertError("loop outside the kernel body")
    return src[:body + 3] + "    uint macport_iterations = 0u;\n" + src[body + 3:]


def convert_kernel_variant(uv, all_cbs, hlslcc, tmp, sink=None, label=""):
    code = bytes(uv["code"])
    if code[:4] != b"DXBC":
        raise ConvertError("code is not DXBC")
    dec = dd.decls(code)
    rdef = build_rdef(dec, uv, all_cbs)
    hash16, chunks = dxbc_split(code)
    chunks = [(b"RDEF", rdef)] + [c for c in chunks if c[0] != b"RDEF"]
    src, binds = run_hlslcc(hlslcc, dxbc_join(hash16, chunks), tmp)
    src = guard_loops(src)
    if sink:
        sink(src, label)

    def cbname(n):
        return "Globals" if n == "$Globals" else n

    out = dict(uv)
    out["cbs"], tables = [], []
    for b, index in zip(uv["cbs"], uv["cbVariantIndices"]):
        name = cbname(b["name"])
        if name not in binds["cb"]:
            continue
        if not 0 <= index < len(all_cbs):
            raise ConvertError("no constant table for %s" % name)
        out["cbs"].append(dict(b, name=name, bindPoint=binds["cb"][name]))
        tables.append((index, metal_cbuffer(all_cbs[index], name, msl_layout(src, name))))
    out["textures"] = [dict(b, bindPoint=binds["tex"][b["name"]][0],
                            samplerBindPoint=binds["tex"][b["name"]][1] if binds["tex"][b["name"]][1] >= 0 else -1)
                       for b in uv["textures"] if b["name"] in binds["tex"]]
    out["builtinSamplers"] = []  # inline samplers become constexpr samplers in the Metal source

    def buffers(pool):
        res = []
        for b in pool:
            if b["name"] in binds["buf"]:
                res.append(dict(b, bindPoint=binds["buf"][b["name"]]))
            elif b["name"] in binds["tex"]:  # typed Buffer<> / RWTexture bound as a texture
                res.append(dict(b, bindPoint=binds["tex"][b["name"]][0]))
        return res

    out["inBuffers"] = buffers(uv["inBuffers"])
    out["outBuffers"] = buffers(uv["outBuffers"])
    tg = uv["threadGroupSize"]
    out["code"] = struct.pack("<IIIHHHH", METAL_MAGIC, METAL_VERSION, METAL_HEADER_SIZE, tg[0], tg[1], tg[2],
                              METAL_FLAGS) + src.encode()
    return out, tables


def convert_compute_shader(tt, hlslcc, tmp, sink=None):
    """Converts a ComputeShader object (typetree dict) in place. Returns stats."""
    stats = dict(name=tt["m_Name"], kernels=0, failed=0, errors={})
    d3d = [v for v in tt["variants"] if v["targetRenderer"] == RENDERER_D3D11]
    if not d3d or any(v["targetRenderer"] == RENDERER_METAL for v in tt["variants"]):
        stats["skipped"] = True
        return stats
    new_variants = []
    for v in d3d:
        nv = dict(v, targetRenderer=RENDERER_METAL)
        kernels = []
        buffers = [dict(c, name="Globals" if c["name"] == "$Globals" else c["name"],
                        params=[dict(p, type=1 if p["type"] == 2 else p["type"]) for p in c["params"]])
                   for c in v["constantBuffers"]]
        claimed = set()
        for k in v["kernels"]:
            uvs = []
            for uv in k["uniqueVariants"]:
                try:
                    uvs.append(convert_kernel_variant(uv, v["constantBuffers"], hlslcc, tmp, sink,
                                                      "%s_%s_%d" % (tt["m_Name"], k["name"], stats["kernels"] + stats["failed"])))
                    stats["kernels"] += 1
                except (ConvertError, KeyError) as e:
                    stats["failed"] += 1
                    msg = (str(e) or type(e).__name__)[:200]
                    stats["errors"][msg] = stats["errors"].get(msg, 0) + 1
                    uvs.append(None)
            if any(u is None for u in uvs):
                continue  # keep indices consistent: a kernel with any failed variant is dropped
            variants = []
            for nuv, tables in uvs:
                indices = []
                for index, table in tables:
                    if index not in claimed:
                        buffers[index] = table
                        claimed.add(index)
                    elif buffers[index] != table:  # kernels that shared a D3D table can differ in Metal
                        if table not in buffers:
                            buffers.append(table)
                        index = buffers.index(table)
                    claimed.add(index)
                    indices.append(index)
                nuv["cbVariantIndices"] = indices
                variants.append(nuv)
            kernels.append(dict(k, uniqueVariants=variants))
        nv["kernels"] = kernels
        nv["constantBuffers"] = buffers
        new_variants.append(nv)
    tt["variants"] = new_variants
    return stats


# ---------------------------------------------------------------- files
def convert_file(path, tree, hlslcc, sink=None):
    from gameport.typetree import SerializedFile, rewrite_file, write_object
    sf = SerializedFile(str(path))
    report, replacements = [], {}
    try:
        with tempfile.TemporaryDirectory(dir=os.environ.get("TMPDIR")) as tmp:
            for pid, o in sorted(sf.objects.items()):
                if o["class_id"] != COMPUTE:
                    continue
                tt = sf.read_object(pid, tree)
                st = convert_compute_shader(tt, hlslcc, tmp, sink)
                report.append(st)
                if not st.get("skipped"):
                    replacements[pid] = write_object(tt, tree, sf.e)
        if not replacements:
            return report
        out = str(path) + ".compute-tmp"
        rewrite_file(sf, replacements, out)
    finally:
        sf.data.close()
    check = SerializedFile(out)  # the written file must parse again
    try:
        for pid in replacements:
            check.read_object(pid, tree)
    finally:
        check.data.close()
    os.replace(out, path)
    return report


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("data", help="converted Data folder (CoreKeeper.app/Contents/Resources/Data)")
    ap.add_argument("--porter", default=str(ROOT / "work/tools/game-porter"), help="game-porter checkout")
    ap.add_argument("--layout", default=str(ROOT / "src/layouts/compute_shader.json"))
    ap.add_argument("--check", action="store_true", help="compile every kernel with the Metal compiler (metalcheck)")
    ap.add_argument("--report", help="write the per-shader report here (JSON)")
    a = ap.parse_args()
    sys.path.insert(0, str(Path(a.porter) / "converter"))
    from gameport.typetree import SerializedFile
    hlslcc = str(Path(a.porter) / "tools/hlslcc/build/hlslcc_cli")
    tree = json.load(open(a.layout))
    sources = tempfile.mkdtemp(prefix="compute-msl-") if a.check else None

    def sink(src, label):
        if sources:
            with open(os.path.join(sources, label.replace("/", "_") + ".metal"), "w") as f:
                f.write(src)

    data, reports = Path(a.data), {}
    for p in sorted(data.iterdir()):
        if not p.is_file() or p.suffix in (".resS", ".resource", ".json", ".txt", ".dat", ".xml", ".info", ".config"):
            continue
        try:
            sf = SerializedFile(str(p))
        except Exception:
            continue
        has = any(o["class_id"] == COMPUTE for o in sf.objects.values())
        sf.data.close()
        if not has:
            continue
        reports[p.name] = convert_file(p, tree, hlslcc, sink if a.check else None)
        for st in reports[p.name]:
            print("%-24s %-22s kernels=%d failed=%d%s" % (p.name, st["name"], st["kernels"], st["failed"],
                  " (already converted)" if st.get("skipped") else ""))
            for msg, n in st["errors"].items():
                print("    %dx %s" % (n, msg))
    failed = sum(st["failed"] for r in reports.values() for st in r)
    if a.check and sources:
        tool = Path(a.porter) / "tools/metalcheck/metalcheck"
        run = subprocess.run([str(tool), sources], capture_output=True, text=True)
        results = [json.loads(l) for l in run.stdout.splitlines() if l.startswith("{")]
        bad = [r for r in results if not r["ok"]]
        print("Metal compile check: %d kernels, %d failed" % (len(results), len(bad)))
        for r in bad[:10]:
            print("  ", r["file"], r["error"][:300].replace("\n", " "))
        failed += len(bad)
    if a.report:
        json.dump(reports, open(a.report, "w"), indent=1)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
