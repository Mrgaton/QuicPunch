import { ml_dsa65 } from '@noble/post-quantum/ml-dsa.js';
import { sha3_384 } from '@noble/hashes/sha3.js';
import { bytesToHex } from '@noble/hashes/utils.js';

export function verifyRelease(spki, payload, signature) {
  // DER SubjectPublicKeyInfo with id-ml-dsa-65, absent parameters and zero unused bits.
  if (spki.length !== 1974 || bytesToHex(spki.subarray(0,22)) !== '308207b2300b0609608648016503040312038207a100')
    throw Error('Clave pública ML-DSA-65 incorrecta.');
  return signature.length === 3309 && ml_dsa65.verify(signature, payload, spki.subarray(22));
}

export const sha3 = bytes => bytesToHex(sha3_384(bytes));
