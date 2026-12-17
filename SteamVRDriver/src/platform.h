// The few system differences between the Windows and Linux builds: sockets and the exported entry point.
#pragma once

#ifdef _WIN32

#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#define DRIVER_EXPORT extern "C" __declspec(dllexport)

inline bool StartSockets()
{
    WSADATA wsaData;
    return WSAStartup(MAKEWORD(2, 2), &wsaData) == 0;
}

inline void StopSockets()
{
    WSACleanup();
}

inline int LastSocketError()
{
    return WSAGetLastError();
}

inline void SetReceiveTimeout(SOCKET socket, int milliseconds)
{
    DWORD timeout = milliseconds;
    setsockopt(socket, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char *>(&timeout), sizeof(timeout));
}

#else

#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>

#include <cerrno>

#define DRIVER_EXPORT extern "C" __attribute__((visibility("default")))

using SOCKET = int;
constexpr SOCKET INVALID_SOCKET = -1;
constexpr int SOCKET_ERROR = -1;

inline bool StartSockets()
{
    return true;
}

inline void StopSockets() {}

inline int LastSocketError()
{
    return errno;
}

inline int closesocket(SOCKET socket)
{
    return close(socket);
}

inline void SetReceiveTimeout(SOCKET socket, int milliseconds)
{
    timeval timeout{milliseconds / 1000, (milliseconds % 1000) * 1000};
    setsockopt(socket, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
}

#endif
