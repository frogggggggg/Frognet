"""Compile-check the game outside Unity: C# with Unity's own Roslyn, shaders with Tools/hlslc.py. Prints only errors.

usage: python Tools/check.py            C# + every pass of shaders changed in git (and shaders including changed .hlsl)
       python Tools/check.py --all      C# + every Viral shader / compute shader
       python Tools/check.py --cs       C# only
       python Tools/check.py --shaders  changed shaders only
       python Tools/check.py --full     also run fxc's optimizer (slow: ~1.5 min for LegSimulation; catches
                                        optimizer-only errors such as failed loop unrolls). Default skips it.
       python Tools/check.py --hook     Stop hook: C# / shaders changed since the last clean run, silent if none;
                                        exit 2 with the errors on stderr (Claude sees them and fixes them)

C#: the Viral assembly (Assets/Viral/Viral.asmdef, Assets/Viral/**/*.cs minus Editor/), then Viral.Editor (the Editor/
folders) against it. File lists from disk (the csproj's is often stale). References, defines and language version come from Viral.csproj (falling back to
Assembly-CSharp.csproj until Unity has generated it): its HintPaths, and its project references as
Library/ScriptAssemblies/<name>.dll. The old project's scripts in Assets/ are another assembly and aren't checked.
Shaders: every pass (by index) / kernel, in parallel, default variant only (check a keyword variant by hand:
hlslc.py ... KEYWORD); hull / domain stages and CGPROGRAM shaders aren't checked (listed as notes).
"""
import json, os, re, subprocess, sys, tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
VIRAL = os.path.join(ROOT, 'Assets', 'Viral')
CSPROJ = next(p for p in (os.path.join(ROOT, n + '.csproj') for n in ('Viral', 'Assembly-CSharp')) if os.path.exists(p))
SHADER_EXT = ('.shader', '.compute')
INCLUDE_EXT = ('.hlsl', '.cginc')
WORK = os.path.join(tempfile.gettempdir(), 'frognet-check')
STATE = os.path.join(WORK, 'last-clean.json')
os.makedirs(WORK, exist_ok=True)


def rel(p): return os.path.relpath(p, ROOT).replace('\\', '/')


# ---------- C# ----------

def cs_files(editor=False):
    """The Viral assembly's files, or (editor) Viral.Editor's: those under an Editor/ folder."""
    files = []
    for d, dirs, fs in os.walk(VIRAL):
        dirs[:] = [x for x in dirs if not x.endswith('~') and (editor or x != 'Editor')]
        if editor and os.sep + 'Editor' + os.sep not in d + os.sep: continue
        files += [os.path.join(d, f) for f in fs if f.endswith('.cs')]
    return sorted(files)


def check_cs(files, name='check', extra_refs=()):
    proj = open(CSPROJ, encoding='utf-8').read()
    defines = re.search(r'<DefineConstants>(.*?)</DefineConstants>', proj).group(1)
    lang = (re.search(r'<LangVersion>(.*?)</LangVersion>', proj) or [None, '9.0'])[1]
    refs = re.findall(r'<HintPath>(.*?)</HintPath>', proj)
    for proj_ref in re.findall(r'<ProjectReference Include="(.*?)\.csproj"', proj):
        dll = os.path.join(ROOT, 'Library', 'ScriptAssemblies', proj_ref + '.dll')
        if os.path.exists(dll): refs.append(dll)
    engine = next(r for r in refs if r.endswith('UnityEngine.dll'))
    data = engine[:engine.index(os.sep + 'Managed' + os.sep)] if os.sep + 'Managed' + os.sep in engine \
        else engine[:engine.index('/Managed/')]
    dotnet = os.path.join(data, 'NetCoreRuntime', 'dotnet.exe')
    csc = os.path.join(data, 'DotNetSdkRoslyn', 'csc.dll')

    # Per process: several checks can run at once (hook + agents) and must not share the rsp / dll.
    rsp = os.path.join(WORK, '%s-%d.rsp' % (name, os.getpid()))
    with open(rsp, 'w', encoding='utf-8') as f:
        f.write('-nostdlib+ -noconfig -target:library -nologo -langversion:%s -nowarn:0169,0414,0649,0162,0168,0219\n' % lang)
        f.write('-out:"%s"\n' % dll_path(name))
        for r in extra_refs: f.write('-r:"%s"\n' % r)
        f.write('-define:%s\n' % defines)
        for r in refs: f.write('-r:"%s"\n' % os.path.join(ROOT, r) if not os.path.isabs(r) else '-r:"%s"\n' % r)
        for s in files: f.write('"%s"\n' % s)
    out = subprocess.run([dotnet, csc, '@' + rsp], cwd=ROOT, capture_output=True, text=True, errors='replace')
    os.remove(rsp)
    text = (out.stdout + out.stderr).splitlines()
    errors = sorted({l.replace(ROOT + os.sep, '').strip() for l in text if re.search(r'\berror CS\d+', l)})
    if out.returncode != 0 and not errors:  # never report a failed compile as clean
        errors = ['compiler exit %d: %s' % (out.returncode, ' | '.join(l.strip() for l in text[-5:]))]
    return errors, out.returncode == 0 and not errors


def dll_path(name): return os.path.join(WORK, '%s-%d.dll' % (name, os.getpid()))


# Mathf.Max / Min with 3+ arguments take a params float[]: an allocation per call (40 KB/frame in FarField once).
PARAMS_MINMAX = re.compile(r'Mathf\.(Max|Min)\(')


def params_minmax(files):
    found = []
    for path in files:
        src = open(path, encoding='utf-8', errors='replace').read()
        for m in PARAMS_MINMAX.finditer(src):
            depth, commas, i = 0, 0, m.end()
            while i < len(src):
                c = src[i]
                if c in '([{': depth += 1
                elif c in ')]}':
                    if depth == 0: break
                    depth -= 1
                elif c == ',' and depth == 0: commas += 1
                i += 1
            if commas >= 2:
                found.append('%s(%d): error: Mathf.%s with %d arguments allocates a params array; nest 2-argument calls'
                             % (rel(path), src.count('\n', 0, m.start()) + 1, m.group(1), commas + 1))
    return found


# Domain reload is off when entering play mode (fast Play), so static state survives from the last session: every static
# that holds state must be reset in a [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
# method in the same file (its name must appear in one), or say why not with '// static-ok: <why>' on its line.
# State = a non-readonly / non-const static field, a static event, a static auto-property with a setter, or a static
# readonly collection (List / Dictionary / HashSet / Queue / Stack / LinkedList; its contents are state).
STATIC_DECL = re.compile(  # one line: modifiers, type (generics may hold tuples), first name, then ; = , or { get/set
    r'^[ \t]*(?:\[[^\]\n]*\][ \t]*)*(?:(?:public|private|protected|internal|new|unsafe|volatile)[ \t]+)*static[ \t]+'
    r'(?P<mods>(?:(?:public|private|protected|internal|readonly|volatile|event)[ \t]+)*)'
    r'(?P<type>[\w.]+(?:<[^;={}\n]*>)?(?:\[[, \t]*\])*\??|\([^;={}\n]*\)(?:\[[, \t]*\])*)[ \t]+(?P<name>\w+)[ \t]*'
    r'(?P<end>;|=(?!>)|,|\{[ \t]*(?:get|set|private|protected|internal|public))', re.M)
COLLECTIONS = ('List<', 'Dictionary<', 'HashSet<', 'Queue<', 'Stack<', 'LinkedList<', 'SortedList<', 'SortedDictionary<')
RESET_ATTR = re.compile(r'RuntimeInitializeLoadType\.SubsystemRegistration\)\]')

def _strip(src):  # comments and strings out, same length, so offsets and line numbers hold
    out = re.sub(r'//[^\n]*|/\*.*?\*/|@"(?:[^"]|"")*"|\$?"(?:\\.|[^"\\\n])*"|\'(?:\\.|[^\'\\])\'',
                 lambda m: re.sub(r'[^\n]', ' ', m.group(0)), src, flags=re.S)
    return out

def _reset_bodies(code):
    bodies = []
    for m in RESET_ATTR.finditer(code):
        close = code.find(')', code.find('(', m.end()))  # the method's parameter list
        if close < 0: continue
        rest = code[close + 1:].lstrip()
        if rest.startswith('=>'):
            start = close + 1 + (len(code) - close - 1 - len(rest))
            bodies.append(code[start:code.find(';', start) + 1])
            continue
        i = code.find('{', close)
        depth, j = 0, i
        while 0 <= j < len(code):
            depth += code[j] == '{'
            depth -= code[j] == '}'
            j += 1
            if depth == 0: break
        bodies.append(code[i:j])
    return ' '.join(bodies)


def _names(code, m):  # every name a field declaration declares: `static int a = -1, b;` -> a, b
    if m.group('end') != '=' and m.group('end') != ',': return [m.group('name')]
    names, depth, i, part = [m.group('name')], 0, m.end('name'), ''
    while i < len(code):
        c = code[i]
        if c in '([{<': depth += 1
        elif c in ')]}>': depth -= 1
        elif c == ';' and depth <= 0: break
        elif c == ',' and depth == 0:
            nm = re.match(r'\s*(\w+)\s*(?:=|,|;)', code[i + 1:])
            if nm: names.append(nm.group(1))
        i += 1
    return names


def static_state(files):
    found = []
    for path in files:
        src = open(path, encoding='utf-8-sig', errors='replace').read()
        code = _strip(src)
        resets = _reset_bodies(code)
        lines = src.split('\n')
        for m in STATIC_DECL.finditer(code):
            ln = code.count('\n', 0, m.start())
            if 'static-ok' in lines[ln]: continue
            typ, end, mods = m.group('type'), m.group('end'), m.group('mods')
            if typ in ('class', 'struct', 'enum', 'interface', 'const', 'delegate', 'void', 'operator'): continue
            if re.search(r'>\s*\w+\s*\(', typ): continue  # `static List<float> Hit(... List<Vector4> spheres`: a method
            readonly, is_event = 'readonly' in mods, 'event' in mods
            if end.startswith('{'):  # property: only an auto-property with a setter is state
                tail = code[m.end('name'):code.find('}', m.end('name')) + 1]
                if not re.search(r'\bset\s*;', tail): continue
            elif readonly and not any(typ.startswith(c) or ('.' + c) in typ for c in COLLECTIONS): continue
            for name in _names(code, m):  # (DontSave GameObjects: see the loop after this one)
                if not re.search(r'\b' + name + r'\b', resets):
                    found.append('%s(%d): error: static %s%s is not reset at play start (domain reload is off): reset it in a '
                                 'SubsystemRegistration method, or mark the line // static-ok: <why>'
                                 % (rel(path), ln + 1, 'event ' if is_event else '', name))
        # A DontSave GameObject outlives play mode; made directly, last session's copy lingers (PlayObjects.Make cleans up).
        for m in re.finditer(r'new GameObject\([^;]*?hideFlags\s*=\s*HideFlags\.(?:HideAnd)?DontSave', code):
            ln = code.count('\n', 0, m.start())
            if 'static-ok' not in lines[ln]:
                found.append('%s(%d): error: a DontSave GameObject outlives play mode: make it with PlayObjects.Make, or '
                             'mark the line // static-ok: <how its leftover is destroyed>' % (rel(path), ln + 1))
    return found


# ---------- shaders ----------

def viral_shaders():
    found = []
    for d, dirs, fs in os.walk(VIRAL):
        dirs[:] = [x for x in dirs if not x.endswith('~')]
        found += [os.path.join(d, f) for f in fs if f.endswith(SHADER_EXT + INCLUDE_EXT)]
    return found


def affected(changed):
    """Shaders to check for a set of changed shader / include files: the shaders themselves plus every shader that
    includes a changed include, transitively."""
    every = viral_shaders()
    text = {p: open(p, encoding='utf-8', errors='replace').read() for p in every}
    dirty, todo = set(), [c for c in changed]
    while todo:
        p = todo.pop()
        if p in dirty: continue
        dirty.add(p)
        if p.endswith(INCLUDE_EXT):
            name = os.path.basename(p)
            todo += [q for q in every if re.search(r'#\s*include\s+"[^"]*\b' + re.escape(name) + '"', text[q])]
    return sorted(p for p in dirty if p.endswith(SHADER_EXT))


def run_hlslc(args, full):
    env = dict(os.environ)
    if not full: env['HLSLC_FAST'] = '1'
    out = subprocess.run([sys.executable, os.path.join(ROOT, 'Tools', 'hlslc.py')] + args, cwd=ROOT, env=env,
                         capture_output=True, text=True, errors='replace')
    # hlslc prints warnings too; keep the verdict lines and errors only
    text = '\n'.join(l for l in (out.stdout + out.stderr).splitlines() if 'warning' not in l.lower())
    return out.returncode == 0, text.strip()


def shader_jobs(path):
    """hlslc argument lists for every kernel / pass of a shader, plus notes on what can't be checked."""
    src = open(path, encoding='utf-8', errors='replace').read()
    if path.endswith('.compute'):
        return [['compute', path, k] for k in re.findall(r'^\s*#pragma\s+kernel\s+(\w+)', src, re.M)], []
    if 'HLSLPROGRAM' not in src:
        return [], [rel(path) + ': no HLSLPROGRAM (skipped)']
    include = re.search(r'HLSLINCLUDE(.*?)ENDHLSL', src, re.S)
    include = include.group(1) if include else ''
    jobs, notes = [], []
    for i, m in enumerate(re.finditer(r'HLSLPROGRAM(.*?)ENDHLSL', src, re.S)):
        body = m.group(1)
        vs = re.search(r'#pragma\s+vertex\s+(\w+)', body) or re.search(r'#pragma\s+vertex\s+(\w+)', include)
        ps = re.search(r'#pragma\s+fragment\s+(\w+)', body) or re.search(r'#pragma\s+fragment\s+(\w+)', include)
        if vs and ps: jobs.append(['shader', path, '#%d' % i, vs.group(1), ps.group(1)])
        else: notes.append('%s pass #%d: no vertex/fragment pragma (skipped)' % (rel(path), i))
    return jobs, notes


def check_shaders(paths, full):
    """Every pass / kernel of the given shaders, in parallel. Returns (failure texts, notes, failed shader count)."""
    from concurrent.futures import ThreadPoolExecutor
    jobs, notes = [], []
    for p in paths:
        j, n = shader_jobs(p)
        jobs += j
        notes += n
    with ThreadPoolExecutor(max_workers=os.cpu_count() or 4) as pool:
        results = list(pool.map(lambda a: (a[1], run_hlslc(a, full)), jobs))
    fails = [text for _, (ok, text) in results if not ok]
    return fails, notes, len({p for p, (ok, _) in results if not ok})


# ---------- change tracking ----------

def git_dirty():
    out = subprocess.run(['git', 'status', '--porcelain', '--untracked-files=all', '--', 'Assets/Viral'], cwd=ROOT,
                         capture_output=True, text=True).stdout
    paths = [os.path.join(ROOT, l[3:].strip().strip('"')) for l in out.splitlines()]
    return [p for p in paths if p.endswith(SHADER_EXT + INCLUDE_EXT) and os.path.exists(p)]


def stamps(paths): return {rel(p): os.path.getmtime(p) for p in paths}


def load_state():
    try: return json.load(open(STATE))
    except (OSError, ValueError): return {}


# ---------- main ----------

def main():
    args = set(sys.argv[1:])
    hook = '--hook' in args
    if hook:
        try:
            if json.loads(sys.stdin.read() or '{}').get('stop_hook_active'): return 0  # one fix-up round per turn
        except ValueError: pass
    do_cs = not (args & {'--shaders'})
    do_shaders = not (args & {'--cs'})

    files = cs_files()
    editor_files = cs_files(editor=True)
    shaders_all = viral_shaders()
    now = stamps(files + editor_files + shaders_all)
    last = load_state()
    changed_since = [os.path.join(ROOT, p) for p, t in now.items() if last.get(p) != t]

    if hook:
        do_cs = any(p.endswith('.cs') for p in changed_since)
        shader_targets = affected([p for p in changed_since if p.endswith(SHADER_EXT + INCLUDE_EXT)])
        if last == {}: shader_targets = affected(git_dirty())  # first run: no baseline, check what git says changed
        if not do_cs and not shader_targets: return 0
    elif '--all' in args:
        shader_targets = sorted(p for p in shaders_all if p.endswith(SHADER_EXT))
    else:
        shader_targets = affected(git_dirty())

    report, ok = [], True
    if do_cs:
        errors, cs_ok = check_cs(files)
        if cs_ok:  # Viral.Editor against the Viral dll just built
            ed_errors, ed_ok = check_cs(editor_files, 'check-editor', [dll_path('check')])
            errors += ed_errors
            cs_ok &= ed_ok
        for n in ('check', 'check-editor'):
            if os.path.exists(dll_path(n)): os.remove(dll_path(n))
        lint = params_minmax(files) + static_state(files)
        errors += lint
        cs_ok &= not lint
        ok &= cs_ok
        report.append('C#: %d files, %s' % (len(files) + len(editor_files), 'OK' if cs_ok else '%d error(s)' % len(errors)))
        report += ['  ' + e for e in errors[:40]]
        if len(errors) > 40: report.append('  ... %d more' % (len(errors) - 40))
    if do_shaders:
        fails, notes, bad = check_shaders(shader_targets, '--full' in args)
        report += fails
        ok &= bad == 0
        report.append('Shaders: %d checked, %s' % (len(shader_targets), 'OK' if bad == 0 else '%d failed' % bad))
        if not hook: report += ['  note: ' + n for n in notes]

    if ok:
        json.dump(now, open(STATE, 'w'))
        if hook: return 0
    text = '\n'.join(report)
    if hook:
        sys.stderr.write('Compile check (Tools/check.py) found errors; fix them:\n' + text + '\n')
        return 2
    print(text)
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
