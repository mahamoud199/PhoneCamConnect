cmake_minimum_required(VERSION 3.16)
project(PhoneCamConnectFilter LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

if(MSVC)
    set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
    add_compile_options(/W4 /EHsc /permissive-)
endif()

add_library(PhoneCamConnectFilter SHARED
    PhoneCamFilter.cpp
    PhoneCamFilter.h
    PhoneCamFilter.def
)

target_link_libraries(PhoneCamConnectFilter PRIVATE
    strmiids
    ole32
    oleaut32
    advapi32
    uuid
    winmm
)

target_compile_definitions(PhoneCamConnectFilter PRIVATE
    UNICODE
    _UNICODE
)

add_executable(test_filter test_filter.cpp)
target_link_libraries(test_filter PRIVATE ole32 oleaut32 strmiids uuid)
target_compile_definitions(test_filter PRIVATE UNICODE _UNICODE)
