"""Share exact game bytes across the ordered downstream link of one room.

Use one encoder and one decoder per authenticated link, in the same order as
the outer DATA records. Decode even a retired seat's in-flight records. Drop
both dictionaries when the link ends. Admission, credentials and upstream
traffic must stay outside this codec. The checksum detects accidental stream
or implementation errors. Authentication belongs to the transport.
"""

from collections import OrderedDict
import struct
import zlib


MAX_RAW = 32768
_HEADER = struct.Struct('!2sQHI')  # version, record number, size/format, CRC of plain bytes
MAX_ENCODED = MAX_RAW + _HEADER.size
_VERSION = b'E1'
_FLAG = 0x8000
_LENGTH = struct.Struct('!H')
_REF = struct.Struct('!HHH')  # length with flag, backward distance, offset
_CACHE_BYTES = 1024 * 1024
_CACHE_BLOCKS = 512
_MAX_REFS = 128
_MATCH = 32

# Index every 31st byte on insertion, probe every 8th byte on lookup. Coprime
# strides cover every relative TCP alignment within 248 bytes. An exact match
# of the whole block bypasses this search entirely.
_INDEX_STEP = 31
_PROBE_STEP = 8


class _History:
    def __init__(self, *, extended_history=False):
        # E1 distances count committed records, independently of eviction.
        # A larger decoder can still read the original window. Only issue
        # longer references when both ends agreed on the same larger limits.
        scale = 4 if extended_history else 1
        self._cache_bytes = _CACHE_BYTES * scale
        self._cache_blocks = _CACHE_BLOCKS * scale
        self._blocks = OrderedDict()
        self._size = 0
        self._last = 0
        self._sequence = 0

    def _index(self, number, data, add):
        pass  # The decoder only needs the original bytes.

    def _commit(self, data, literals):
        # Only refer to earlier complete records. Insert once, after the whole
        # block has been encoded or successfully decoded. A literal prefix can
        # therefore never evict bytes referenced later in its own block.
        self._sequence += 1
        if literals < _MATCH:
            return
        while len(self._blocks) >= self._cache_blocks or self._size + len(data) > self._cache_bytes:
            number, old = self._blocks.popitem(last=False)
            self._size -= len(old)
            self._index(number, old, False)
        self._last += 1
        self._blocks[self._last] = data
        self._size += len(data)
        self._index(self._last, data, True)


class Encoder(_History):
    """Encode one arbitrary, nonempty read from a game socket without waiting."""

    def __init__(self, *, extended_history=False):
        super().__init__(extended_history=extended_history)
        self._whole = {}
        self._anchors = {}

    def _index(self, number, data, add):
        anchors = self._anchors
        offsets = range(0, len(data) - _MATCH + 1, _INDEX_STEP)
        if add:
            self._whole[data] = number
            # Repeated runs favour an early occurrence with a longer suffix.
            for pos in reversed(offsets):
                anchors[data[pos:pos + _MATCH]] = (number, pos)
        else:
            del self._whole[data]
            for pos in offsets:
                key = data[pos:pos + _MATCH]
                if anchors.get(key) == (number, pos):
                    del anchors[key]

    def _parts(self, data):
        size = len(data)
        number = self._whole.get(data)
        if number is not None:
            return _REF.pack(_FLAG | (size - 1), self._last - number, 0), 0

        # Matching uses bytes, never a hash alone or a predicted frame number.
        # A miss or a short unmatched tail is sent literally on this same read.
        segments = bytearray()
        start = literals = 0
        find = self._anchors.get
        for _ in range(_MAX_REFS):
            for pos in range(start, size - _MATCH + 1, _PROBE_STEP):
                hit = find(data[pos:pos + _MATCH])
                if hit is not None:
                    break
            else:
                break
            number, offset = hit
            block = self._blocks[number]

            # Extend the verified anchor in each direction. Slice comparisons
            # stay in C even for a 32 KiB read. Binary search only on mismatch.
            left = min(pos - start, offset)
            if left and data[pos-left:pos] != block[offset-left:offset]:
                lo, hi = 0, left
                while hi - lo > 1:
                    mid = (lo + hi) // 2
                    if data[pos-mid:pos] == block[offset-mid:offset]:
                        lo = mid
                    else:
                        hi = mid
                left = lo
            right = min(size - pos, len(block) - offset)
            if data[pos:pos+right] != block[offset:offset+right]:
                lo, hi = _MATCH, right
                while hi - lo > 1:
                    mid = (lo + hi) // 2
                    if data[pos:pos+mid] == block[offset:offset+mid]:
                        lo = mid
                    else:
                        hi = mid
                right = lo

            if pos - left > start:
                length = pos - left - start
                literals += length
                segments += _LENGTH.pack(length - 1)
                segments += data[start:pos-left]
            segments += _REF.pack(_FLAG | (left + right - 1), self._last - number, offset - left)
            start = pos + right
            if start == size:
                break
        if not start:
            return data, size
        if start < size:
            literals += size - start
            segments += _LENGTH.pack(size - start - 1)
            segments += data[start:]
        return bytes(segments), literals

    def encode(self, data: bytes) -> bytes:
        if not isinstance(data, bytes) or not 1 <= len(data) <= MAX_RAW:
            raise ValueError('Invalid edge source size')
        size = len(data)
        body, literals = self._parts(data) if size >= _MATCH and self._blocks else (data, size)
        tag = size - 1
        if len(body) < size:
            tag |= _FLAG
        else:
            body, literals = data, size
        encoded = _HEADER.pack(_VERSION, self._sequence, tag, zlib.crc32(data)) + body
        self._commit(data, literals)
        return encoded


class Decoder(_History):
    """Validate one ordered record and return its complete original read."""

    def _expand(self, data, size):
        if len(data) - _HEADER.size >= size:
            raise ValueError('Invalid edge reference encoding')
        out = bytearray()
        pos = _HEADER.size
        refs = literals = 0
        was_literal = False
        while pos < len(data):
            if pos + _LENGTH.size > len(data):
                raise ValueError('Truncated edge entry')
            tag, = _LENGTH.unpack_from(data, pos)
            count = (tag & ~_FLAG) + 1
            if count > size - len(out):
                raise ValueError('Excess edge output')
            if tag & _FLAG:
                refs += 1
                if count < _MATCH or refs > _MAX_REFS or pos + _REF.size > len(data):
                    raise ValueError('Invalid edge reference')
                _, distance, offset = _REF.unpack_from(data, pos)
                pos += _REF.size
                block = self._blocks.get(self._last - distance)
                if block is None or offset + count > len(block):
                    raise ValueError('Missing edge reference')
                out += block[offset:offset + count]
                was_literal = False
            else:
                pos += _LENGTH.size
                if was_literal or pos + count > len(data):
                    raise ValueError('Invalid edge literal')
                out += data[pos:pos + count]
                pos += count
                literals += count
                was_literal = True
        if not refs or len(out) != size:
            raise ValueError('Incomplete edge output')
        return bytes(out), literals

    def decode(self, data: bytes) -> bytes:
        if not isinstance(data, bytes) or not _HEADER.size < len(data) <= MAX_ENCODED:
            raise ValueError('Invalid edge record size')
        version, sequence, tag, expected = _HEADER.unpack_from(data)
        if version != _VERSION or sequence != self._sequence:
            raise ValueError('Unexpected edge record')
        size = (tag & ~_FLAG) + 1
        if tag & _FLAG:
            plain, literals = self._expand(data, size)
        else:
            if len(data) != _HEADER.size + size:
                raise ValueError('Invalid edge literal size')
            plain, literals = data[_HEADER.size:], size
        if zlib.crc32(plain) != expected:
            raise ValueError('Edge record checksum mismatch')
        self._commit(plain, literals)
        return plain
