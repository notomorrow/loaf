cmake_minimum_required(VERSION 3.30)

# loafcore is a shared library over Crumb.Client that Loaf calls through a small C API. It builds Crumb's own modules
# from a Crumb checkout, with Crumb's configurations, compiler flags and vcpkg manifest, so the two never disagree.
set(LOAF_CRUMB_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/../../crumb" CACHE PATH "The Crumb checkout loafcore builds against")
cmake_path(ABSOLUTE_PATH LOAF_CRUMB_ROOT NORMALIZE OUTPUT_VARIABLE _loaf_crumb_root)

if(NOT EXISTS "${_loaf_crumb_root}/Source/Crumb/Client")
	message(FATAL_ERROR "No Crumb checkout at ${_loaf_crumb_root}. Set LOAF_CRUMB_ROOT to one.")
endif()

list(APPEND CMAKE_MODULE_PATH "${_loaf_crumb_root}/cmake")
include(CRConfigurations)

project(LoafCore LANGUAGES C CXX)

# Included here, before Crumb's own folder, so the flags they add apply to loafcore as well as to Crumb's modules.
include(CRPlatform)
include(CRWarnings)

set(CMAKE_FIND_PACKAGE_TARGETS_GLOBAL ON)

# Crumb's own sources are built without warnings as errors, so a newer compiler's new warning in Crumb can't stop a
# Loaf build. loafcore itself keeps them as errors below.
set(CR_WARNINGS_AS_ERRORS OFF CACHE BOOL "Treat compiler warnings as errors in Crumb code" FORCE)
set(CR_BUILD_TESTS OFF CACHE BOOL "Build the doctest executable for each module" FORCE)
set(CR_BUILD_GUI OFF CACHE STRING "Build the crumbui desktop client" FORCE)
add_subdirectory("${_loaf_crumb_root}" crumb EXCLUDE_FROM_ALL)

file(GLOB loaf_sources CONFIGURE_DEPENDS
	"${CMAKE_CURRENT_SOURCE_DIR}/Source/*.cpp"
	"${CMAKE_CURRENT_SOURCE_DIR}/Source/*.hpp"
	"${CMAKE_CURRENT_SOURCE_DIR}/Include/*.h")

add_library(loafcore SHARED ${loaf_sources})
target_include_directories(loafcore
	PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}/Include"
	PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/Source")
target_compile_definitions(loafcore PRIVATE LOAF_CORE_BUILD)
cr_target_link_modules(loafcore Crumb.Cli)
cr_set_warnings(loafcore)
target_compile_options(loafcore PRIVATE $<IF:$<CXX_COMPILER_ID:MSVC>,/WX,-Werror>)

if(APPLE)
	# An older Crumb has its own operator new and delete, for its programs. In a library they are on one side only: libc++,
	# which is outside it, makes some of the strings and paths that are freed in here, and .NET's libraries share its
	# symbols. So loafcore goes without them.
	set(_loaf_global_new "${_loaf_crumb_root}/Source/Core/Memory/GlobalNew.cpp")
	if(EXISTS "${_loaf_global_new}")
		set_source_files_properties("${_loaf_global_new}" TARGET_DIRECTORY Core PROPERTIES HEADER_FILE_ONLY ON)
	endif()

	# Only the C API is exported, as from the DLL.
	target_link_options(loafcore PRIVATE "LINKER:-exported_symbol,_Loaf*")
endif()

# The front end looks for the library beside itself, so the build puts it in one folder whatever the configuration.
set_target_properties(loafcore PROPERTIES
	RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/$<CONFIG>"
	LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/$<CONFIG>"
	ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/lib/$<CONFIG>")
