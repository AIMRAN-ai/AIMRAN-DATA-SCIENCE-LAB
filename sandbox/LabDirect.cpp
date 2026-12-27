// AIMRAN's private interpreter entry points. No Python or R code is loaded
// unless Windows confirms this process already has an AppContainer token.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <shellapi.h>
#include <filesystem>
#include <thread>
#include <string>
#include <vector>
#include <iostream>
#include <stdexcept>
#include <fstream>
#pragma comment(lib,"shell32.lib")
using namespace std;
namespace fs = std::filesystem;
int lab_launch(int,wchar_t**);
wstring quote(const wstring&);
void check(BOOL,const char*);

static bool inside() {
    HANDLE token;
    check(OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&token),"token");
    DWORD flag=0, size=0;
    check(GetTokenInformation(token,TokenIsAppContainer,&flag,sizeof(flag),&size),"container");
    CloseHandle(token);
    return flag!=0;
}

static int runPython(int argc,wchar_t** argv,const fs::path& dll) {
    if(!dll.is_absolute() || dll.extension()!=L".dll") throw runtime_error("Invalid Python runtime");
    auto module=LoadLibraryExW(dll.c_str(),nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    if(!module) check(FALSE,"CPython DLL");
    auto mainProc=reinterpret_cast<int(__cdecl*)(int,wchar_t**)>(GetProcAddress(module,"Py_Main"));
    if(!mainProc) throw runtime_error("Missing Py_Main");
    return mainProc(argc,argv);
}

static int runNative(int argc,wchar_t** argv,const fs::path& exe,bool backup) {
    // The generic R front end chooses the command from its image name.
    // Invoke the x64 Rscript program directly so the backup suffix cannot
    // accidentally select interactive R when processing a script.
    auto image=exe;
    if(exe.filename()==L"Rscript.exe" && exe.parent_path().filename()==L"bin")
        image=exe.parent_path()/L"x64"/L"Rscript.exe";
    wstring cmd=quote(image.wstring());
    for(int i=1;i<argc;i++) cmd+=L" "+quote(argv[i]);
    STARTUPINFOW info{sizeof(info)};
    info.dwFlags=STARTF_USESTDHANDLES;
    info.hStdInput=GetStdHandle(STD_INPUT_HANDLE);
    info.hStdOutput=GetStdHandle(STD_OUTPUT_HANDLE);
    info.hStdError=GetStdHandle(STD_ERROR_HANDLE);
    PROCESS_INFORMATION pi{};
    check(CreateProcessW((image.wstring()+(backup ? L".lab-original" : L"")).c_str(),cmd.data(),nullptr,nullptr,
        TRUE,CREATE_NO_WINDOW,nullptr,nullptr,&info,&pi),"private tool");
    CloseHandle(pi.hThread);
    WaitForSingleObject(pi.hProcess,INFINITE);
    DWORD code=1;
    GetExitCodeProcess(pi.hProcess,&code);
    CloseHandle(pi.hProcess);
    return static_cast<int>(code);
}

// Bridge bytes only. The AppContainer receives anonymous pipes rather than
// inheriting host files, terminals, sockets or handles from the calling app.
static void pump(HANDLE input,HANDLE output,bool stdinPipe) {
    char buffer[16384];
    DWORD n, sent, mode;
    const bool terminal=!stdinPipe && GetConsoleMode(output,&mode);
    while(ReadFile(input,buffer,sizeof(buffer),&n,nullptr) && n) {
        if(terminal) for(DWORD i=0;i<n;i++) if(buffer[i]=='\x1b') buffer[i]='?';
        for(DWORD offset=0;offset<n;offset+=sent)
            if(!WriteFile(output,buffer+offset,n-offset,&sent,nullptr) || !sent) {
                if(stdinPipe) CloseHandle(output);
                else CloseHandle(input);
                return;
            }
    }
    CloseHandle(stdinPipe ? output : input);
}

// libuv walks the drive root during realpath(). Map only the read-only Node
// distribution for this invocation, with no access to the host's C:\ root.
struct NodeDrive {
    wstring name,path;
    void map(const fs::path& directory) {
        path=L"\\??\\"+directory.wstring();
        wchar_t found[4096];
        for(wchar_t c=L'Y';c>=L'D';--c) {
            wstring candidate=wstring(1,c)+L":";
            if(QueryDosDeviceW(candidate.c_str(),found,4096) || GetLastError()!=ERROR_FILE_NOT_FOUND) continue;
            if(DefineDosDeviceW(DDD_NO_BROADCAST_SYSTEM|DDD_RAW_TARGET_PATH,candidate.c_str(),path.c_str())) {
                name=candidate;
                return;
            }
        }
        throw runtime_error("No free session drive for npm");
    }
    ~NodeDrive() {
        if(!name.empty()) DefineDosDeviceW(DDD_NO_BROADCAST_SYSTEM|DDD_RAW_TARGET_PATH|
            DDD_REMOVE_DEFINITION|DDD_EXACT_MATCH_ON_REMOVE,name.c_str(),path.c_str());
    }
};
static int direct(int argc,wchar_t** argv) try {
    NodeDrive node;
    wchar_t path[32768];
    DWORD n=GetModuleFileNameW(nullptr,path,32768);
    if(!n || n>=32768) throw runtime_error("Invalid launcher location");
    fs::path exe(path);
    ifstream config(fs::path(exe.wstring()+L".lab"),ios::binary);
    string id,library;
    if(!getline(config,id) || !getline(config,library)) throw runtime_error("Missing interpreter configuration");
    const bool r=id=="r" || id=="r-gui" || id=="r-tools";
    const bool utility=id=="rust-build" || id.rfind("tool-",0)==0;
    if(inside()) {
        if(utility) return runNative(argc,argv,fs::u8path(library),false);
        return r ? runNative(argc,argv,exe,true) : runPython(argc,argv,fs::u8path(library));
    }
    vector<wstring> args{L"LabBox",wstring(id.begin(),id.end()),exe.wstring()};
    if(r) {
        fs::path root=fs::u8path(library);
        wstring target=L"\\??\\"+root.wstring(),drive;
        wchar_t existing[4096];
        for(wchar_t c=L'Z';c>=L'D';--c) {
            wstring name=wstring(1,c)+L":";
            if(QueryDosDeviceW(name.c_str(),existing,4096)) {
                if(existing==target) {drive=name; break;}
            } else if(GetLastError()==ERROR_FILE_NOT_FOUND &&
                DefineDosDeviceW(DDD_NO_BROADCAST_SYSTEM|DDD_RAW_TARGET_PATH,name.c_str(),target.c_str())) {
                drive=name; break;
            }
        }
        if(drive.empty()) throw runtime_error("No session drive for R");
        args[2]=drive+L"\\"+exe.lexically_relative(root).wstring();
        check(SetCurrentDirectoryW(fs::path(args[2]).parent_path().c_str()),"R directory");
        SetEnvironmentVariableW(L"R_LIBS_USER",(drive+L"\\library").c_str());
        if(id!="r-tools") args.emplace_back(L"--vanilla");
    } else if(utility) {
        fs::path target=fs::u8path(library);
        if(!target.is_absolute()) throw runtime_error("Expected absolute tool path");
        args[2]=target.wstring();
        if(id=="tool-npm" || id=="tool-npx") {
            node.map(target.parent_path());
            target=fs::path(node.name+L"\\node.exe");
            args[2]=target.wstring();
            check(SetCurrentDirectoryW((node.name+L"\\").c_str()),"Node directory");
            auto script=target.parent_path()/L"node_modules"/L"npm"/L"bin"/
                (id=="tool-npm" ? L"npm-cli.js" : L"npx-cli.js");
            args.push_back(script.wstring());
        } else if(id=="tool-pip") {
            args.insert(args.end(),{L"-I",L"-S",L"-B",L"-c",
                L"import pathlib,runpy,sys; sys.path.insert(0,str(next((pathlib.Path(sys.base_prefix)/'Lib/ensurepip/_bundled').glob('pip-*.whl')))); runpy.run_module('pip',run_name='__main__')"});
        }
    } else {
        args.emplace_back(L"-I");
        args.emplace_back(L"-B");
    }
    for(int i=1;i<argc;i++) args.emplace_back(argv[i]);
    vector<wchar_t*> ptrs;
    for(auto& arg:args) ptrs.push_back(arg.data());
    HANDLE inRead,inWrite,outRead,outWrite,errRead,errWrite;
    check(CreatePipe(&inRead,&inWrite,nullptr,0),"stdin");
    check(CreatePipe(&outRead,&outWrite,nullptr,0),"stdout");
    check(CreatePipe(&errRead,&errWrite,nullptr,0),"stderr");
    HANDLE in=GetStdHandle(STD_INPUT_HANDLE);
    thread out(pump,outRead,GetStdHandle(STD_OUTPUT_HANDLE),false);
    thread err(pump,errRead,GetStdHandle(STD_ERROR_HANDLE),false);
    DWORD mode;
    if(!GetConsoleMode(in,&mode) || argc==1 || wstring(argv[1])==L"-")
        thread(pump,in,inWrite,true).detach();
    else CloseHandle(inWrite);
    SetStdHandle(STD_INPUT_HANDLE,inRead);
    SetStdHandle(STD_OUTPUT_HANDLE,outWrite);
    SetStdHandle(STD_ERROR_HANDLE,errWrite);
    int result=lab_launch(static_cast<int>(ptrs.size()),ptrs.data());
    CloseHandle(inRead); CloseHandle(outWrite); CloseHandle(errWrite);
    out.join(); err.join();
    return result;
} catch(const exception& e) { cerr<<e.what()<<endl; return 125; }
#ifdef LAB_WINDOWLESS
int WINAPI wWinMain(HINSTANCE,HINSTANCE,PWSTR,int) {
    int argc=0;
    auto argv=CommandLineToArgvW(GetCommandLineW(),&argc);
    return argv ? direct(argc,argv) : 125;
}
#else
int wmain(int argc,wchar_t** argv) { return direct(argc,argv); }
#endif
