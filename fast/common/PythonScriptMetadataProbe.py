"""Host-owned, isolated stdlib parser. Source bytes are data and are never executed."""
import ast
import base64
import io
import json
import re
import sys
import tokenize

ALPHABET = '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz'


def canonical(value):
    if not isinstance(value, str):
        return None
    if re.fullmatch(r'[0-9A-Za-z]{22}', value):
        number = 0
        for character in value:
            number = number * 62 + ALPHABET.index(character)
        if not 0 < number < 1 << 128:
            return None
        hexadecimal = f'{number:032x}'
    elif re.fullmatch(r'[0-9a-fA-F]{32}', value):
        hexadecimal = value.lower()
    elif re.fullmatch(r'[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}', value):
        hexadecimal = value.replace('-', '').lower()
    else:
        return None
    if hexadecimal == '0' * 32:
        return None
    return '-'.join((hexadecimal[:8], hexadecimal[8:12], hexadecimal[12:16], hexadecimal[16:20], hexadecimal[20:]))


def inspect(source):
    encoding, _ = tokenize.detect_encoding(io.BytesIO(source).readline)
    tokens = list(tokenize.tokenize(io.BytesIO(source).readline))
    ast.parse(source)
    ids, encodings = [], []
    for token in tokens:
        if token.type == tokenize.COMMENT:
            match = re.fullmatch(r'#\s*@(id|idEncoding)\b(.*)', token.string)
            if match:
                (ids if match[1] == 'id' else encodings).append(match[2].strip())
    if len(ids) > 1 or len(encodings) > 1 or encodings and encodings != ['base62']:
        raise ValueError('invalid metadata')
    source_id = ids[0] if ids else None
    script_id = canonical(source_id)
    if source_id is not None and script_id is None or encodings and source_id is not None and len(source_id) != 22:
        raise ValueError('invalid identity')
    return script_id, source_id, encoding, tokens


def plan(source, token):
    before = inspect(source)
    if before[1] is not None or not re.fullmatch(r'[0-9A-Za-z]{22}', token) or canonical(token) is None:
        raise ValueError('invalid insertion')
    ignored = {tokenize.ENCODING, tokenize.COMMENT, tokenize.NL, tokenize.NEWLINE, tokenize.ENDMARKER, tokenize.DEDENT}
    first = next((item for item in before[3] if item.type not in ignored), None)
    lines = source.splitlines(keepends=True)
    offset = sum(map(len, lines[:first.start[0] - 1])) if first else len(source)
    if offset == 0 and source.startswith(b'\xef\xbb\xbf'):
        offset = 3
    newline = re.search(br'\r\n|\n|\r', source)
    eol = newline[0] if newline else b'\n'
    prefix = source[:offset]
    separator = b'' if not prefix or prefix == b'\xef\xbb\xbf' or prefix.endswith((b'\r', b'\n')) else eol
    inserted = separator + b'# @id ' + token.encode('ascii') + eol
    after = inspect(source[:offset] + inserted + source[offset:])
    if after[:3] != (canonical(token), token, before[2]):
        raise ValueError('encoding changed')
    return {'offset': offset, 'text': inserted.decode('ascii'), 'newId': canonical(token), 'newToken': token}


def main():
    raw = sys.stdin.buffer.read(96 * 1024 * 1024 + 1)
    if len(raw) > 96 * 1024 * 1024:
        raise ValueError('oversized inventory')
    request = json.loads(raw)
    entries = request['entries']
    if not isinstance(entries, list) or len(entries) > 20000:
        raise ValueError('oversized inventory')
    observed, sources, ids = [], [], set()
    total = 0
    for encoded in entries:
        source = base64.b64decode(encoded, validate=True)
        total += len(source)
        if len(source) > 2 * 1024 * 1024 or total > 64 * 1024 * 1024:
            raise ValueError('oversized source')
        script_id, source_id, _, _ = inspect(source)
        if script_id is not None:
            if script_id in ids:
                raise ValueError('duplicate identity')
            ids.add(script_id)
        sources.append(source)
        observed.append({'scriptId': script_id, 'sourceId': source_id})
    index = request['targetIndex']
    if type(index) is not int or not 0 <= index < len(sources):
        raise ValueError('invalid target')
    edit = None
    if request['newToken'] is not None:
        edit = plan(sources[index], request['newToken'])
        if edit['newId'] in ids:
            raise ValueError('duplicate proposed identity')
    result = {'entries': observed, 'edit': edit}
    sys.stdout.buffer.write(json.dumps(result, ensure_ascii=True, separators=(',', ':')).encode('ascii'))


if __name__ == '__main__':
    try:
        main()
    except Exception:
        # Never return Python diagnostics, source lines, values or exception text.
        sys.stdout.buffer.write(b'{"error":"IDENTITY_REPAIR_INVENTORY_AMBIGUOUS"}')
        sys.exit(1)
