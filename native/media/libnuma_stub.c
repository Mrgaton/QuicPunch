// Stands in for libnuma.so.1 on systems without it: MsQuic links to it but works without NUMA.
// NativeAssetBundle loads this copy only when the system has none.
#include <errno.h>

int numa_available(void) { return -1; }
int numa_num_configured_nodes(void) { return 1; }
int numa_node_of_cpu(int cpu) { (void)cpu; return 0; }
int numa_node_to_cpus(int node, void *mask) { (void)node; (void)mask; errno = ENOSYS; return -1; }
