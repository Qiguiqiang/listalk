"""The PC's end of an encrypted session, see PROTOCOL.md "Secure channel"."""

import hashlib
import hmac
import os
import struct
import threading

from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.serialization import Encoding, PublicFormat

HEADER = struct.Struct("!HBBIQ")
MAGIC = 0x5041
TYPE_KX1, TYPE_KX2, TYPE_KX3, TYPE_SEALED = 16, 17, 18, 19
KX2_SIZE = 97
WINDOW = 4096


def _mac(key, data):
    return hmac.new(key, data, hashlib.sha256).digest()


class SecureChannel:
    def __init__(self, sid, first):
        if len(first) != KX2_SIZE:
            raise ValueError("malformed key exchange")
        self.sid = sid
        self.commit = bytes(first[:32])
        self._key = ec.generate_private_key(ec.SECP256R1())
        self._nonce = os.urandom(32)
        self._point = self._key.public_key().public_bytes(Encoding.X962, PublicFormat.UncompressedPoint)
        self._lock = threading.Lock()
        self._sent = self._newest = 0
        self._seen = set()
        self.ready = False
        self.verify_code = self.pair_key = ""

    def second(self):
        return HEADER.pack(MAGIC, TYPE_KX2, 0, self.sid, 0) + self._nonce + self._point

    def on_third(self, payload):
        """The sealed packet carried along, or None when the caller breaks its commitment."""
        nonce, point = payload[:32], payload[32:KX2_SIZE]
        if not hmac.compare_digest(hashlib.sha256(b"LisTalkCam commit" + nonce + point).digest(), self.commit):
            return None
        with self._lock:
            if not self.ready:
                try:
                    theirs = ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), point)
                except ValueError:
                    return None
                self._transcript = hashlib.sha256(b"LisTalkCam channel 1" + struct.pack("!I", self.sid) + self.commit
                                                  + self._nonce + self._point + nonce + point).digest()
                root = _mac(self._transcript, self._key.exchange(ec.ECDH(), theirs))
                self._receive = AESGCM(_mac(root, b"phone to pc\x01"))
                self._send = AESGCM(_mac(root, b"pc to phone\x01"))
                self.pair_key = _mac(root, b"pair key\x01").hex()
                self.verify_code = str(int.from_bytes(_mac(root, b"verify code\x01")[:8], "big") % 900000 + 100000)
                self.ready = True
        return payload[KX2_SIZE:]

    def seal(self, packet):
        with self._lock:
            self._sent += 1
            header = HEADER.pack(MAGIC, TYPE_SEALED, 0, self.sid, self._sent)
            return header + self._send.encrypt(struct.pack("!IQ", 0, self._sent), packet, header)

    def open(self, datagram):
        """The packet inside, or None when it is forged, damaged or was here before."""
        if not self.ready or len(datagram) < HEADER.size + 16:
            return None
        magic, kind, _flags, sid, count = HEADER.unpack_from(datagram)
        with self._lock:
            if (magic, kind, sid) != (MAGIC, TYPE_SEALED, self.sid) or count == 0 \
                    or count + WINDOW <= self._newest or count in self._seen:
                return None
            try:
                packet = self._receive.decrypt(struct.pack("!IQ", 0, count), datagram[HEADER.size:], datagram[:HEADER.size])
            except InvalidTag:
                return None
            self._seen.add(count)
            self._newest = max(self._newest, count)
            if len(self._seen) > 2 * WINDOW:
                self._seen = {c for c in self._seen if c + WINDOW > self._newest}
            return packet

    def prove(self, key, side):
        """Shows knowledge of a key in this very session; worthless in any other."""
        return _mac(key.encode(), f"LisTalkCam {side} ".encode() + self._transcript).hex()

    def proven(self, key, side, given):
        return bool(key) and self.ready and hmac.compare_digest(self.prove(key, side).encode(), str(given).encode())
