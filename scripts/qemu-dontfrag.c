/* Solo para comprobar la distribución ARM64 en un equipo x64. qemu-user no implementa la opción IPV6_DONTFRAG y MsQuic no
 * abre su puerto sin ella. Ignora únicamente ese error; en un equipo ARM64 real no se usa ni se distribuye.
 * La compila y la carga build-desktop-release.ps1. */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <netinet/in.h>
#include <sys/socket.h>

int setsockopt(int fd, int level, int option, const void *value, socklen_t length)
{
    static int (*next)(int, int, int, const void *, socklen_t);
    if (!next) next = dlsym(RTLD_NEXT, "setsockopt");
    int result = next(fd, level, option, value, length);
    return result < 0 && errno == ENOPROTOOPT && level == IPPROTO_IPV6 && option == IPV6_DONTFRAG ? 0 : result;
}
