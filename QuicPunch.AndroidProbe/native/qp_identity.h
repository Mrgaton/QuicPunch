// Keys and X509 objects in this file belong exclusively to the bridge's libcrypto.
#pragma once
#include <openssl/pkcs12.h>
#include <openssl/x509v3.h>
#include <openssl/rand.h>
#include <openssl/err.h>

#define QP_DELEGATION "1.3.6.1.4.1.99999.2"
#define QP_MLDSA "ML-DSA-65"
#define QP_CERT_LIMIT 16384
#define QP_SIGNATURE 3309
#define QP_ROOT_DOMAIN "QuicNet/root/v2"

QP_EXPORT int qp_identity_abi(void) {
    return OpenSSL_version_num() == OPENSSL_VERSION_NUMBER &&
           OPENSSL_VERSION_MAJOR == 4 && OPENSSL_VERSION_MINOR == 1 && OPENSSL_VERSION_PATCH == 1 ? 2 : 0;
}

static EVP_PKEY* qp_private(const unsigned char* input, int length) {
    if (!input || length < 1 || length > QP_CERT_LIMIT) return NULL;
    const unsigned char* p = input;
    PKCS8_PRIV_KEY_INFO* info = d2i_PKCS8_PRIV_KEY_INFO(NULL, &p, length);
    EVP_PKEY* key = info && p == input + length ? EVP_PKCS82PKEY(info) : NULL;
    PKCS8_PRIV_KEY_INFO_free(info);
    return key;
}

QP_EXPORT int qp_key_matches(const unsigned char* der, int length, const unsigned char* public_der, int n) {
    if (!public_der || n <= 0 || n > QP_CERT_LIMIT) return 0;
    EVP_PKEY* private_key = qp_private(der, length);
    const unsigned char* p = public_der;
    EVP_PKEY* public_key = d2i_PUBKEY(NULL, &p, n);
    int ok = private_key && public_key && p == public_der + n &&
             EVP_PKEY_is_a(private_key, QP_MLDSA) && EVP_PKEY_eq(private_key, public_key) == 1;
    EVP_PKEY_free(public_key);
    EVP_PKEY_free(private_key);
    return ok;
}

QP_EXPORT int qp_keygen(int kem, unsigned char* output, int capacity) {
    EVP_PKEY_CTX* ctx = EVP_PKEY_CTX_new_from_name(NULL, kem ? "ML-KEM-768" : QP_MLDSA, NULL);
    EVP_PKEY* key = NULL;
    int ok = ctx && EVP_PKEY_keygen_init(ctx) > 0 && EVP_PKEY_generate(ctx, &key) > 0;
    EVP_PKEY_CTX_free(ctx);
    if (!ok) { EVP_PKEY_free(key); return 0; }
    PKCS8_PRIV_KEY_INFO* info = key ? EVP_PKEY2PKCS8(key) : NULL;
    int n = info ? i2d_PKCS8_PRIV_KEY_INFO(info, NULL) : 0;
    int written = n > 0 && n <= capacity && output ? i2d_PKCS8_PRIV_KEY_INFO(info, &output) : 0;
    PKCS8_PRIV_KEY_INFO_free(info);
    EVP_PKEY_free(key);
    return written;
}

static int qp_names(X509* cert, const char* subject, const char* issuer) {
    X509_NAME* a=X509_NAME_new();
    X509_NAME* b=X509_NAME_new();
    int ok=a && b &&
        X509_NAME_add_entry_by_txt(a,"CN",MBSTRING_ASC,(const unsigned char*)subject,-1,-1,0) &&
        X509_NAME_add_entry_by_txt(b,"CN",MBSTRING_ASC,(const unsigned char*)issuer,-1,-1,0) &&
        X509_set_subject_name(cert,a) && X509_set_issuer_name(cert,b);
    X509_NAME_free(a); X509_NAME_free(b);
    return ok;
}

static int qp_serial(X509* cert, const unsigned char* bytes) {
    BIGNUM* number=BN_bin2bn(bytes,16,NULL);
    ASN1_INTEGER* serial=number ? BN_to_ASN1_INTEGER(number,NULL) : NULL;
    int ok=serial && X509_set_serialNumber(cert,serial);
    ASN1_INTEGER_free(serial); BN_free(number);
    return ok;
}

static int qp_extension(X509* cert, int nid, const char* text) {
    X509_EXTENSION* ext = X509V3_EXT_nconf_nid(NULL, NULL, nid, text);
    int ok = ext && X509_add_ext(cert, ext, -1) == 1;
    X509_EXTENSION_free(ext);
    return ok;
}

// The root SPKI is carried in the signed leaf. Trust is established by the
// external v2 root pin, never by the self-contained contents of a certificate.
QP_EXPORT int qp_issue(const unsigned char* root, int root_len,
        const unsigned char* device, int device_len, int scope, unsigned generation,
        unsigned char* output, int capacity) {
    EVP_PKEY* issuer = qp_private(root, root_len);
    EVP_PKEY* key = qp_private(device, device_len);
    X509* cert = X509_new();
    ASN1_OBJECT* oid = OBJ_txt2obj(QP_DELEGATION, 1);
    ASN1_OCTET_STRING* body = ASN1_OCTET_STRING_new();
    X509_EXTENSION* ext = NULL;
    unsigned char data[4096], serial[16], *spki = data + 6;
    int result = 0, n;
    if (!issuer || !key || !cert || !oid || !body || !output || !generation ||
        (scope < 1 || scope > 4) || !EVP_PKEY_is_a(issuer, QP_MLDSA) ||
        !EVP_PKEY_is_a(key, QP_MLDSA) || EVP_PKEY_eq(issuer, key) == 1) goto done;
    n = i2d_PUBKEY(issuer, NULL);
    if (n <= 0 || n > (int)sizeof(data)-6 || i2d_PUBKEY(issuer, &spki) != n) goto done;
    data[0] = 2; data[1] = (unsigned char)scope;
    for (int i=0; i<4; ++i) data[2+i] = (unsigned char)(generation >> (24-8*i));
    if (RAND_bytes(serial, sizeof(serial)) != 1) goto done;
    serial[0] = (serial[0] & 0x7f) | 1;
    if (!X509_set_version(cert,2) || !qp_serial(cert,serial) ||
        !qp_names(cert,"QuicNet Device","QuicNet Root") ||
        !X509_gmtime_adj(X509_getm_notBefore(cert), -300) ||
        !X509_gmtime_adj(X509_getm_notAfter(cert), 365L*86400) || !X509_set_pubkey(cert,key) ||
        !qp_extension(cert,NID_basic_constraints,"critical,CA:FALSE") ||
        !qp_extension(cert,NID_key_usage,"critical,digitalSignature") ||
        !qp_extension(cert,NID_ext_key_usage,scope>2 ? "serverAuth,clientAuth" : "emailProtection") ||
        !ASN1_OCTET_STRING_set(body,data,n+6)) goto done;
    ext = X509_EXTENSION_create_by_OBJ(NULL,oid,0,body);
    if (!ext || !X509_add_ext(cert,ext,-1) || X509_sign(cert,issuer,NULL) <= 0) goto done;
    n = i2d_X509(cert,NULL);
    if (n > 0 && n <= capacity) result = i2d_X509(cert,&output);
done:
    X509_EXTENSION_free(ext); ASN1_OCTET_STRING_free(body); ASN1_OBJECT_free(oid);
    X509_free(cert); EVP_PKEY_free(key); EVP_PKEY_free(issuer);
    return result;
}

static X509* qp_parse(const unsigned char* der, int length) {
    if (!der || length <= 0 || length > QP_CERT_LIMIT) return NULL;
    const unsigned char* cursor = der;
    X509* cert = d2i_X509(NULL, &cursor, length);
    if (!cert || cursor != der + length) { X509_free(cert); return NULL; }
    return cert;
}

QP_EXPORT int qp_validate(const unsigned char* der, int length, int scope, unsigned char* pin) {
    X509* cert = qp_parse(der,length);
    ASN1_OBJECT* oid = OBJ_txt2obj(QP_DELEGATION,1);
    EVP_PKEY* root = NULL;
    EVP_MD_CTX* hash = EVP_MD_CTX_new();
    int result = 0, index, n;
    unsigned generation = 0;
    const ASN1_OCTET_STRING* body;
    const unsigned char *data, *cursor;
    unsigned hash_len = 0;
    // 1/2 = WAN/Tor device. 3/4 = corresponding TLS-only key.
    unsigned char domain=(unsigned char)(scope>2 ? scope-2 : scope);
    if (scope<1 || scope>4 || !cert || !pin || !oid || !hash || X509_get_version(cert) != 2 ||
        !X509_get0_pubkey(cert) || !EVP_PKEY_is_a(X509_get0_pubkey(cert),QP_MLDSA) ||
        X509_get_signature_nid(cert) != OBJ_txt2nid("2.16.840.1.101.3.4.3.18") ||
        ASN1_TIME_cmp_time_t(X509_get0_notBefore(cert),time(NULL)) != -1 ||
        ASN1_TIME_cmp_time_t(X509_get0_notAfter(cert),time(NULL)) != 1 ||
        (int)ASN1_STRING_get_length(X509_get0_serialNumber(cert)) != 16 ||
        X509_check_ca(cert) != 0 || X509_get_key_usage(cert) != KU_DIGITAL_SIGNATURE ||
        X509_get_extended_key_usage(cert) != (scope>2 ? (XKU_SSL_SERVER|XKU_SSL_CLIENT) : XKU_SMIME) ||
        (X509_get_extension_flags(cert) & (EXFLAG_INVALID | EXFLAG_CRITICAL))) goto done;
    index = X509_get_ext_by_OBJ(cert,oid,-1);
    if (index < 0 || X509_get_ext_by_OBJ(cert,oid,index) >= 0) goto done;
    body = X509_EXTENSION_get_data(X509_get_ext(cert,index));
    n = (int)ASN1_STRING_get_length(body); data = ASN1_STRING_get0_data(body);
    if (n <= 6 || n > 4096 || data[0] != 2 || data[1] != scope) goto done;
    for (int i=0;i<4;i++) generation = (generation<<8) | data[2+i];
    if (!generation || generation > 0x7fffffffU) goto done;
    cursor = data+6;
    root = d2i_PUBKEY(NULL,&cursor,n-6);
    if (!root || cursor != data+n || !EVP_PKEY_is_a(root,QP_MLDSA) ||
        EVP_PKEY_eq(root, X509_get0_pubkey(cert)) == 1 || X509_verify(cert,root) != 1 ||
        EVP_DigestInit_ex(hash,EVP_sha3_256(),NULL) != 1 ||
        EVP_DigestUpdate(hash,QP_ROOT_DOMAIN,sizeof(QP_ROOT_DOMAIN)) != 1 ||
        EVP_DigestUpdate(hash,&domain,1) != 1 || EVP_DigestUpdate(hash,data+6,n-6) != 1 ||
        EVP_DigestFinal_ex(hash,pin,&hash_len) != 1 || hash_len != 32) goto done;
    result = (int)generation;
done:
    EVP_MD_CTX_free(hash); EVP_PKEY_free(root); ASN1_OBJECT_free(oid); X509_free(cert);
    return result;
}

QP_EXPORT int qp_device_pfx(const unsigned char* der, int length, const unsigned char* key_der,
        int key_length, unsigned char* output, int capacity) {
    X509* cert = qp_parse(der,length);
    EVP_PKEY* key = qp_private(key_der,key_length);
    PKCS12* pfx = cert && key && X509_check_private_key(cert,key) == 1 ?
        PKCS12_create(NULL,NULL,key,cert,NULL,0,0,0,0,0) : NULL;
    int n = pfx ? i2d_PKCS12(pfx,NULL) : 0;
    int written = output && n > 0 && n <= capacity ? i2d_PKCS12(pfx,&output) : 0;
    PKCS12_free(pfx); X509_free(cert); EVP_PKEY_free(key);
    return written;
}


// Separate encapsulation key for provisional reachability probes. These keys
// cannot authorize an application, sign messages, or replace TLS keys.
QP_EXPORT int qp_kem_public(const unsigned char* der,int length,unsigned char* output,int cap) {
    EVP_PKEY* key = qp_private(der,length);
    int n = key && EVP_PKEY_is_a(key,"ML-KEM-768") ? i2d_PUBKEY(key,NULL) : 0;
    int result = output && n>0 && n<=cap ? i2d_PUBKEY(key,&output) : 0;
    EVP_PKEY_free(key);
    return result;
}

QP_EXPORT int qp_probe_secret(const unsigned char* der,int length,int opening,
        unsigned char* ciphertext,unsigned char* secret) {
    if (!der || !ciphertext || !secret || length <= 0 || length > QP_CERT_LIMIT) return 0;
    const unsigned char* cursor = der;
    EVP_PKEY* key = opening ? qp_private(der,length) : d2i_PUBKEY(NULL,&cursor,length);
    EVP_PKEY_CTX* ctx = key && EVP_PKEY_is_a(key,"ML-KEM-768") ? EVP_PKEY_CTX_new_from_pkey(NULL,key,NULL) : NULL;
    size_t clen=1088, slen=32;
    int ok = 0;
    if (ctx && opening) ok = EVP_PKEY_decapsulate_init(ctx,NULL)==1 &&
        EVP_PKEY_decapsulate(ctx,secret,&slen,ciphertext,clen)==1;
    else if (ctx && cursor==der+length) ok = EVP_PKEY_encapsulate_init(ctx,NULL)==1 &&
        EVP_PKEY_encapsulate(ctx,ciphertext,&clen,secret,&slen)==1;
    EVP_PKEY_CTX_free(ctx); EVP_PKEY_free(key);
    return ok && slen==32 && clen==1088;
}

QP_EXPORT int qp_sign(const unsigned char* der,int length,const unsigned char* data,int n,unsigned char* sig) {
    EVP_PKEY* key = qp_private(der,length);
    EVP_MD_CTX* ctx = EVP_MD_CTX_new();
    size_t size = QP_SIGNATURE;
    int ok = key && EVP_PKEY_is_a(key,QP_MLDSA) && ctx && data && n>0 && sig &&
        EVP_DigestSignInit(ctx,NULL,NULL,NULL,key)==1 &&
        EVP_DigestSign(ctx,sig,&size,data,(size_t)n)==1 && size==QP_SIGNATURE;
    EVP_MD_CTX_free(ctx); EVP_PKEY_free(key);
    return ok;
}

QP_EXPORT int qp_verify(const unsigned char* der,int length,const unsigned char* data,int n,
        const unsigned char* sig,int sig_length) {
    X509* cert = qp_parse(der,length);
    EVP_MD_CTX* ctx = EVP_MD_CTX_new();
    EVP_PKEY* key = cert ? X509_get0_pubkey(cert) : NULL;
    int ok = key && EVP_PKEY_is_a(key,QP_MLDSA) && ctx && data && n>0 && sig && sig_length==QP_SIGNATURE &&
        EVP_DigestVerifyInit(ctx,NULL,NULL,NULL,key)==1 &&
        EVP_DigestVerify(ctx,sig,QP_SIGNATURE,data,(size_t)n)==1;
    EVP_MD_CTX_free(ctx); X509_free(cert);
    return ok;
}

QP_EXPORT int qp_verify_spki(const unsigned char* der,int length,const unsigned char* data,int n,
        const unsigned char* sig,int sig_length) {
    if (!der || length <= 0 || length > QP_CERT_LIMIT || !data || n <= 0 || !sig || sig_length != QP_SIGNATURE) return 0;
    const unsigned char* cursor = der;
    EVP_PKEY* key = d2i_PUBKEY(NULL,&cursor,length);
    EVP_MD_CTX* ctx = EVP_MD_CTX_new();
    int ok = key && cursor == der+length && EVP_PKEY_is_a(key,QP_MLDSA) && ctx &&
        EVP_DigestVerifyInit(ctx,NULL,NULL,NULL,key)==1 &&
        EVP_DigestVerify(ctx,sig,QP_SIGNATURE,data,(size_t)n)==1;
    EVP_MD_CTX_free(ctx); EVP_PKEY_free(key);
    return ok;
}

#include <openssl/cms.h>
// Separate recipient credential. Only the authenticated WAN device signs it.
// Its serial is stable across process restarts and changes with the key.
QP_EXPORT int qp_mail_cert(const unsigned char* device,int dn,const unsigned char* kem,int kn,
        unsigned char* output,int capacity) {
    EVP_PKEY* issuer = qp_private(device,dn);
    EVP_PKEY* key = qp_private(kem,kn);
    X509* cert = X509_new();
    unsigned char spki[2048], *p = spki, id[32];
    unsigned h = 0;
    int n, result = 0;
    if (!issuer || !key || !cert || !output || !EVP_PKEY_is_a(issuer,QP_MLDSA) ||
        !EVP_PKEY_is_a(key,"ML-KEM-768") || (n=i2d_PUBKEY(key,NULL))<=0 || n>2048 ||
        i2d_PUBKEY(key,&p)!=n || EVP_Digest(spki,n,id,&h,EVP_sha3_256(),NULL)!=1 || h!=32) goto done;
    id[0] = (id[0] & 127) | 1;
    if (!X509_set_version(cert,2) || !qp_serial(cert,id) ||
        !qp_names(cert,"QuicNet Mail","QuicNet Device") ||
        !X509_gmtime_adj(X509_getm_notBefore(cert),-300) ||
        !X509_gmtime_adj(X509_getm_notAfter(cert),365L*86400) || !X509_set_pubkey(cert,key) ||
        !qp_extension(cert,NID_basic_constraints,"critical,CA:FALSE") ||
        !qp_extension(cert,NID_key_usage,"critical,keyEncipherment") || X509_sign(cert,issuer,NULL)<=0) goto done;
    n = i2d_X509(cert,NULL);
    if (n>0 && n<=capacity) result = i2d_X509(cert,&output);
done:
    X509_free(cert); EVP_PKEY_free(key); EVP_PKEY_free(issuer);
    return result;
}

QP_EXPORT int qp_check_mail(const unsigned char* device,int dn,const unsigned char* recipient,int rn) {
    X509* signer = qp_parse(device,dn);
    X509* cert = qp_parse(recipient,rn);
    int ok = signer && cert && X509_get0_pubkey(cert) && EVP_PKEY_is_a(X509_get0_pubkey(cert),"ML-KEM-768") &&
        X509_get_key_usage(cert)==KU_KEY_ENCIPHERMENT && ASN1_TIME_cmp_time_t(X509_get0_notAfter(cert),time(NULL))==1 &&
        ASN1_TIME_cmp_time_t(X509_get0_notBefore(cert),time(NULL))==-1 && X509_get0_pubkey(signer) &&
        EVP_PKEY_is_a(X509_get0_pubkey(signer),QP_MLDSA) && X509_verify(cert,X509_get0_pubkey(signer))==1;
    X509_free(cert); X509_free(signer);
    return ok;
}

#ifndef OPENSSL_NO_CMS
static CMS_ContentInfo* qp_read_cms(const unsigned char* data,int length,int nid) {
    const unsigned char* p=data;
    CMS_ContentInfo* cms=d2i_CMS_ContentInfo(NULL,&p,length);
    if (!cms || p!=data+length || OBJ_obj2nid(CMS_get0_type(cms))!=nid) {
        CMS_ContentInfo_free(cms); return NULL;
    }
    return cms;
}
#endif

QP_EXPORT int qp_mail_cms(int opening,const unsigned char* key_der,int kn,const unsigned char* signer_der,int sn,
        const unsigned char* recipient_der,int rn,const unsigned char* data,int n,unsigned char* output,int capacity) {
#if defined(OPENSSL_NO_CMS) || !defined(CMS_RECIPINFO_KEM)
    return 0;
#else
    if (!data || !output || n<=0 || n>49152 || capacity<=0) return 0;
    EVP_PKEY* key=qp_private(key_der,kn);
    X509 *signer=qp_parse(signer_der,sn), *recipient=qp_parse(recipient_der,rn);
    CMS_ContentInfo *inner=NULL,*outer=NULL;
    BIO *source=BIO_new_mem_buf(data,n), *mid=BIO_new(BIO_s_mem()), *dest=BIO_new(BIO_s_mem());
    STACK_OF(X509)* trusted=sk_X509_new_null();
    STACK_OF(CMS_RecipientInfo)* recipients;
    int result=0;
    char* bytes=NULL;
    long len;
    if (!key || !signer || !recipient || !trusted || !mid || !dest || !source ||
        !X509_get0_pubkey(signer) || !EVP_PKEY_is_a(X509_get0_pubkey(signer),QP_MLDSA) ||
        !X509_get0_pubkey(recipient) || !EVP_PKEY_is_a(X509_get0_pubkey(recipient),"ML-KEM-768") ||
        X509_check_private_key(opening ? recipient : signer,key)!=1) goto done;
    if (!opening) {
        inner=CMS_sign(NULL,NULL,NULL,NULL,CMS_BINARY|CMS_PARTIAL);
        if (!inner || !CMS_add1_signer(inner,signer,key,EVP_sha512(),CMS_NOCERTS|CMS_NOSMIMECAP) ||
            !CMS_final(inner,source,NULL,CMS_BINARY) || !i2d_CMS_bio(mid,inner)) goto done;
        outer=CMS_encrypt(NULL,NULL,EVP_aes_256_gcm(),CMS_PARTIAL|CMS_BINARY);
        if (!outer || !CMS_add1_recipient(outer,recipient,NULL,NULL,0) ||
            !CMS_final(outer,mid,NULL,CMS_BINARY) || !i2d_CMS_bio(dest,outer)) goto done;
    } else {
        outer=qp_read_cms(data,n,NID_id_smime_ct_authEnvelopedData);
        if (!outer || !(recipients=CMS_get0_RecipientInfos(outer)) || sk_CMS_RecipientInfo_num(recipients)!=1 ||
            CMS_RecipientInfo_type(sk_CMS_RecipientInfo_value(recipients,0))!=CMS_RECIPINFO_KEM ||
            !CMS_decrypt(outer,key,recipient,NULL,mid,CMS_BINARY)) goto done;
        len=BIO_get_mem_data(mid,&bytes);
        if (len<=0 || len>49152) goto done;
        inner=qp_read_cms((unsigned char*)bytes,(int)len,NID_pkcs7_signed);
        if (!inner || CMS_is_detached(inner)!=0 || sk_CMS_SignerInfo_num(CMS_get0_SignerInfos(inner))!=1 ||
            !sk_X509_push(trusted,signer) ||
            !CMS_verify(inner,trusted,NULL,NULL,dest,CMS_NOINTERN|CMS_NO_SIGNER_CERT_VERIFY|CMS_BINARY)) goto done;
    }
    len=BIO_get_mem_data(dest,&bytes);
    if (len>0 && len<=capacity) { memcpy(output,bytes,len); result=(int)len; }
done:
    sk_X509_free(trusted); CMS_ContentInfo_free(inner); CMS_ContentInfo_free(outer);
    BIO_free(source); BIO_free(mid); BIO_free(dest);
    X509_free(signer); X509_free(recipient); EVP_PKEY_free(key);
    return result;
#endif
}

// Called after qp_validate. Returns the signed SPKI, or the device SPKI for
// per-device generation tracking independent of certificate renewal.
QP_EXPORT int qp_credential_key(const unsigned char* der,int length,int authority,unsigned char* output,int limit) {
    X509* cert=qp_parse(der,length);
    ASN1_OBJECT* oid=OBJ_txt2obj(QP_DELEGATION,1);
    int index=cert && oid ? X509_get_ext_by_OBJ(cert,oid,-1) : -1;
    int result=0;
    if (index>=0 && output && authority) {
        const ASN1_OCTET_STRING* body=X509_EXTENSION_get_data(X509_get_ext(cert,index));
        int n=(int)ASN1_STRING_get_length(body)-6;
        if (n>0 && n<=limit) { memcpy(output,ASN1_STRING_get0_data(body)+6,n); result=n; }
    } else if (index>=0 && output && X509_get0_pubkey(cert)) {
        int n=i2d_PUBKEY(X509_get0_pubkey(cert),NULL);
        if (n>0 && n<=limit) result=i2d_PUBKEY(X509_get0_pubkey(cert),&output);
    }
    ASN1_OBJECT_free(oid); X509_free(cert); return result;
}

// Recovery only. Never called by the remote credential verifier.
QP_EXPORT int qp_renew_needed(const unsigned char* der,int length,int* generation) {
    X509* cert=qp_parse(der,length);
    ASN1_OBJECT* oid=OBJ_txt2obj(QP_DELEGATION,1);
    int index=cert && oid ? X509_get_ext_by_OBJ(cert,oid,-1) : -1;
    int result=0;
    time_t soon=time(NULL)+30*86400;
    if (index>=0 && generation && ASN1_TIME_cmp_time_t(X509_get0_notAfter(cert),soon)==-1) {
        const ASN1_OCTET_STRING* body=X509_EXTENSION_get_data(X509_get_ext(cert,index));
        if ((int)ASN1_STRING_get_length(body)>6) {
            const unsigned char* data=ASN1_STRING_get0_data(body);
            unsigned value=0;
            for (int i=0;i<4;i++) value=(value<<8)|data[2+i];
            if (value>0 && value<0x7fffffffU) { *generation=(int)value; result=1; }
        }
    }
    ASN1_OBJECT_free(oid); X509_free(cert); return result;
}
