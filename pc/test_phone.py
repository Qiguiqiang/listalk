"""The phone's side of the encrypted channel, for the tests here."""

import hashlib
import json
import os
import struct

from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.serialization import Encoding, PublicFormat

import phone_audio_pc as pab
from secure_channel import HEADER, MAGIC, TYPE_KX1, TYPE_KX2, TYPE_KX3, TYPE_SEALED, SecureChannel, _mac


class Phone(SecureChannel):
    def __init__(self, sock, pc):
        super().__init__(int.from_bytes(os.urandom(4), "big"), bytes(97))
        self.sock, self.pc = sock, pc
        self.commit = hashlib.sha256(b"LisTalkCam commit" + self._nonce + self._point).digest()
        self.sock.sendto(HEADER.pack(MAGIC, TYPE_KX1, 0, self.sid, 0) + self.commit.ljust(97, b"\0"), pc)
        while True:
            data = sock.recv(4096)
            if data[2] == TYPE_KX2:
                break
        nonce, point = data[16:48], data[48:]
        self._transcript = hashlib.sha256(b"LisTalkCam channel 1" + struct.pack("!I", self.sid) + self.commit
                                          + nonce + point + self._nonce + self._point).digest()
        theirs = ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), point)
        root = _mac(self._transcript, self._key.exchange(ec.ECDH(), theirs))
        self._send, self._receive = AESGCM(_mac(root, b"phone to pc\x01")), AESGCM(_mac(root, b"pc to phone\x01"))
        self.pair_key = _mac(root, b"pair key\x01").hex()
        self.ready = True

    def hello(self, body):
        body = body if isinstance(body, bytes) else json.dumps(body).encode()
        self.sock.sendto(HEADER.pack(MAGIC, TYPE_KX3, 0, self.sid, 0) + self._nonce + self._point
                         + self.seal(pab.pack_packet(pab.TYPE_HELLO, payload=body)), self.pc)

    def send(self, kind, payload=b"", **kwargs):
        self.sock.sendto(self.seal(pab.pack_packet(kind, payload=payload, **kwargs)), self.pc)

    def recv(self):
        while True:
            data = self.sock.recv(4096)
            if data[2] == TYPE_SEALED:
                return pab.unpack_packet(self.open(data))
