cmake_minimum_required(VERSION 3.24)
project(Sunder VERSION 1.0.0 LANGUAGES NONE)
include(CMakePackageConfigHelpers)

# Package a previously built and tested static library. No Rust toolchain is
# discovered here or in the installed CMake package.
if(NOT IS_ABSOLUTE "${SUNDER_ARCHIVE}" OR NOT EXISTS "${SUNDER_ARCHIVE}")
  message(FATAL_ERROR "Pass the absolute path of the sunder-c static library")
endif()
if(NOT SUNDER_RID MATCHES "^(win|linux|osx)-(x64|arm64)$" OR
   NOT SUNDER_ABI MATCHES "^(msvc|gnullvm|gnu|darwin)$" OR
   NOT SUNDER_SYSTEM_LIBRARIES MATCHES "^[a-zA-Z0-9._;-]+$")
  message(FATAL_ERROR "Missing or invalid native target metadata")
endif()
get_filename_component(SUNDER_LIBRARY "${SUNDER_ARCHIVE}" NAME)
if(NOT SUNDER_LIBRARY MATCHES "^(libsunder_c\\.a|sunder_c\\.lib)$")
  message(FATAL_ERROR "Unexpected static library name")
endif()

set(config lib/cmake/Sunder)
configure_package_config_file(cmake/SunderConfig.cmake.in SunderConfig.cmake
  INSTALL_DESTINATION "${config}" NO_CHECK_REQUIRED_COMPONENTS_MACRO)
write_basic_package_version_file(SunderConfigVersion.cmake
  VERSION "${PROJECT_VERSION}" COMPATIBILITY SameMajorVersion ARCH_INDEPENDENT)
install(FILES "${CMAKE_CURRENT_BINARY_DIR}/SunderConfig.cmake"
              "${CMAKE_CURRENT_BINARY_DIR}/SunderConfigVersion.cmake" DESTINATION "${config}")
install(FILES include/sunder.h include/sunder.hpp include/sunder_ui.h include/sunder_ui.hpp DESTINATION include)
install(FILES "${SUNDER_ARCHIVE}" DESTINATION lib)
install(FILES README.md ../../LICENSE DESTINATION .)
