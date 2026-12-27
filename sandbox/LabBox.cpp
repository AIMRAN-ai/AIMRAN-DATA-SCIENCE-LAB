// Small native launcher. Never execute workload code in this process.
#define _WIN32_WINNT 0x0A00
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <userenv.h>
#include <sddl.h>
#include <iostream>
#include <string>
#include <vector>
#include <map>
#include <algorithm>
#include <array>
#include <cwctype>
#include <stdexcept>
#pragma comment(lib,"userenv.lib")
#pragma comment(lib,"advapi32.lib")
using namespace std;

void check(BOOL ok, const char* where) {
    if (!ok) throw runtime_error(string(where) + " failed: " + to_string(GetLastError()));
}
struct Handle {
    HANDLE h = nullptr;
    ~Handle() { if (h) CloseHandle(h); }
    Handle() = default;
    Handle(const Handle&) = delete;
};
wstring quote(const wstring& s) {
    wstring out = L"\"";
    size_t slashes=0;
    for (auto c : s) {
        if (c==L'\\') { ++slashes; continue; }
        if (c==L'"') out.append(slashes+1,L'\\');
        out.append(slashes,L'\\'); slashes=0;
        out+=c;
    }
    out.append(slashes*2,L'\\');
    return out+L'"';
}
wstring variable(const wchar_t* key) {
    wchar_t value[32768];
    DWORD n=GetEnvironmentVariableW(key,value,32768);
    return n && n<32768 ? wstring(value,n) : L"";
}
int lab_launch(int argc,wchar_t** argv) try {
    if(argc<3) throw runtime_error("usage: LabBox <profile> <absolute executable> [arguments]");
    const wstring id=argv[1];
    if(id.empty() || id.size()>48 || id.find_first_not_of(L"abcdefghijklmnopqrstuvwxyz0123456789-")!=wstring::npos)
        throw runtime_error("invalid profile id");
    const wstring name=L"Aimran.Lab.v1."+id;
    PSID sid=nullptr;
    HRESULT hr=CreateAppContainerProfile(name.c_str(),name.c_str(),L"Isolated AIMRAN worker",nullptr,0,&sid);
    if(hr==HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS))
        hr=DeriveAppContainerSidFromAppContainerName(name.c_str(),&sid);
    if(FAILED(hr)) throw runtime_error("AppContainer profile error "+to_string(hr));
    LPWSTR sidText=nullptr;
    check(ConvertSidToStringSidW(sid,&sidText),"SID");
    if(wstring(argv[2])==L"--identity") { wcout<<sidText<<endl; return 0; }
    LPWSTR folder=nullptr;
    hr=GetAppContainerFolderPath(sidText,&folder);
    if(FAILED(hr)) throw runtime_error("AppContainer folder error "+to_string(hr));
    const wstring scratch=wstring(folder)+L"\\Temp";
    const auto packages=wstring(folder).rfind(L"\\Packages\\");
    if(packages==wstring::npos) throw runtime_error("unexpected AppContainer storage layout");
    if(!CreateDirectoryW(scratch.c_str(),nullptr) && GetLastError()!=ERROR_ALREADY_EXISTS)
        check(FALSE,"profile storage");
    const wstring exe=argv[2];
    if(exe.size()<4 || exe[1]!=L':' || (exe[2]!=L'\\' && exe[2]!=L'/'))
        throw runtime_error("absolute executable required");
    wstring cmd=quote(exe);
    for(int i=3;i<argc;++i) cmd+=L" "+quote(argv[i]);
    map<wstring,wstring> vars;
    for(auto k : {L"SystemRoot",L"WINDIR",L"SystemDrive",L"NUMBER_OF_PROCESSORS",L"PROCESSOR_ARCHITECTURE"})
        if(!variable(k).empty()) vars[k]=variable(k);
    for(auto k : {L"USERPROFILE",L"HOME",L"TEMP",L"TMP",L"TMPDIR",L"APPDATA",L"MPLCONFIGDIR"})
        vars[k]=scratch;
    // Windows derives the lowbox TEMP path from LOCALAPPDATA during process startup.
    vars[L"LOCALAPPDATA"]=wstring(folder).substr(0,packages);
    vars[L"PATH"]=exe.substr(0,exe.find_last_of(L"\\/"))+L";"+variable(L"SystemRoot")+L"\\System32";
    for(auto k : {L"AIMRAN_MANAGED",L"PYTHONNOUSERSITE",L"PYTHONUTF8",L"PYTHONDONTWRITEBYTECODE"})
        vars[k]=L"1";
    if(id==L"r" || id==L"r-gui" || id==L"r-tools")
        vars[L"R_LIBS_USER"]=variable(L"R_LIBS_USER");
    // Only AppContainer storage is writable. Tool arguments cannot grant
    // network capabilities or add paths to the host environment.
    if(id==L"rust-build" || id==L"tool-rustup") {
        vars[L"CARGO_NET_OFFLINE"]=L"true";
        vars[L"CARGO_HOME"]=scratch+L"\\cargo";
        vars[L"CARGO_TARGET_DIR"]=scratch+L"\\target";
        vars[L"RUSTUP_HOME"]=scratch+L"\\rustup";
        vars[L"CARGO_BUILD_JOBS"]=L"2";
    } else if(id==L"tool-npm" || id==L"tool-npx") {
        vars[L"npm_config_cache"]=scratch+L"\\npm";
        vars[L"npm_config_offline"]=L"true";
        vars[L"npm_config_ignore_scripts"]=L"true";
        vars[L"npm_config_audit"]=L"false";
        vars[L"npm_config_prefix"]=scratch;
    } else if(id==L"tool-dotnet") {
        vars[L"DOTNET_CLI_HOME"]=scratch;
        vars[L"DOTNET_CLI_TELEMETRY_OPTOUT"]=L"1";
        vars[L"DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"]=L"1";
        vars[L"DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"]=L"1";
        vars[L"NUGET_PACKAGES"]=scratch+L"\\nuget";
    } else if(id==L"tool-uv" || id==L"tool-pip") {
        vars[L"UV_OFFLINE"]=L"1";
        vars[L"UV_NO_CONFIG"]=L"1";
        vars[L"UV_PYTHON_DOWNLOADS"]=L"never";
        vars[L"UV_CACHE_DIR"]=scratch+L"\\uv";
        vars[L"PIP_NO_INDEX"]=L"1";
        vars[L"PIP_DISABLE_PIP_VERSION_CHECK"]=L"1";
        vars[L"PIP_CACHE_DIR"]=scratch+L"\\pip";
    }
    vars[L"OPENBLAS_NUM_THREADS"]=L"1";
    if (id==L"python" || id==L"r" || id==L"rust")
        vars[L"AIMRAN_PIPE"]=L"1";
    vars[L"OMP_NUM_THREADS"]=L"1";
    vector<wchar_t> env;
    for(auto& kv:vars) {
        auto item=kv.first+L"="+kv.second;
        env.insert(env.end(),item.begin(),item.end()); env.push_back(0);
    }
    env.push_back(0);

    Handle job; job.h=CreateJobObjectW(nullptr,nullptr);
    check(job.h!=nullptr,"job");
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limit{};
    limit.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE|JOB_OBJECT_LIMIT_ACTIVE_PROCESS|JOB_OBJECT_LIMIT_JOB_MEMORY;
    limit.BasicLimitInformation.ActiveProcessLimit=12;
    limit.JobMemoryLimit=SIZE_T(3)*1024*1024*1024;
    check(SetInformationJobObject(job.h,JobObjectExtendedLimitInformation,&limit,sizeof(limit)),"job limits");
    JOBOBJECT_CPU_RATE_CONTROL_INFORMATION cpu{};
    cpu.ControlFlags=JOB_OBJECT_CPU_RATE_CONTROL_ENABLE|JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP;
    cpu.CpuRate=5000;
    check(SetInformationJobObject(job.h,JobObjectCpuRateControlInformation,&cpu,sizeof(cpu)),"cpu limit");

    STARTUPINFOEXW si{};
    si.StartupInfo.cb=sizeof(si);
    SIZE_T size=0;
    InitializeProcThreadAttributeList(nullptr,3,0,&size);
    vector<BYTE> attrs(size);
    si.lpAttributeList=reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attrs.data());
    check(InitializeProcThreadAttributeList(si.lpAttributeList,3,0,&size),"attribute list");
    SECURITY_CAPABILITIES caps{};
    caps.AppContainerSid=sid;
    check(UpdateProcThreadAttribute(si.lpAttributeList,0,PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES,&caps,sizeof(caps),nullptr,nullptr),"capabilities");
    check(UpdateProcThreadAttribute(si.lpAttributeList,0,PROC_THREAD_ATTRIBUTE_JOB_LIST,&job.h,sizeof(HANDLE),nullptr,nullptr),"job assignment");
    // Inherit only anonymous stdio pipes provided by the broker. No user console,
    // files, host tokens or job handles may be inherited by the worker.
    array<HANDLE,3> pipes{};
    int index=0;
    for (auto code:{STD_INPUT_HANDLE,STD_OUTPUT_HANDLE,STD_ERROR_HANDLE}) {
        HANDLE original=GetStdHandle(code);
        if (GetFileType(original)!=FILE_TYPE_PIPE)
            throw runtime_error("redirect all three streams using the lab broker");
        check(DuplicateHandle(GetCurrentProcess(),original,GetCurrentProcess(),
            &pipes[index++],0,TRUE,DUPLICATE_SAME_ACCESS),"duplicate stream");
    }
    si.StartupInfo.dwFlags=STARTF_USESTDHANDLES;
    si.StartupInfo.hStdInput=pipes[0];
    si.StartupInfo.hStdOutput=pipes[1];
    si.StartupInfo.hStdError=pipes[2];
    check(UpdateProcThreadAttribute(si.lpAttributeList,0,PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
        pipes.data(),sizeof(pipes),nullptr,nullptr),"handle allowlist");
    PROCESS_INFORMATION pi{};
    check(CreateProcessW(exe.c_str(),cmd.data(),nullptr,nullptr,TRUE,
        EXTENDED_STARTUPINFO_PRESENT|CREATE_SUSPENDED|CREATE_UNICODE_ENVIRONMENT|CREATE_NO_WINDOW,
        env.data(),nullptr,&si.StartupInfo,&pi),"sandbox launch");
    for (auto pipe:pipes) CloseHandle(pipe);
    DeleteProcThreadAttributeList(si.lpAttributeList);
    Handle child,thread,token;
    child.h=pi.hProcess; thread.h=pi.hThread;
    check(OpenProcessToken(child.h,TOKEN_QUERY,&token.h),"worker token");
    DWORD len=0;
    GetTokenInformation(token.h,TokenAppContainerSid,nullptr,0,&len);
    vector<BYTE> data(len);
    check(GetTokenInformation(token.h,TokenAppContainerSid,data.data(),len,&len),"worker identity");
    PSID actual=reinterpret_cast<TOKEN_APPCONTAINER_INFORMATION*>(data.data())->TokenAppContainer;
    BOOL member=FALSE;
    check(IsProcessInJob(child.h,job.h,&member),"worker job");
    if(!actual || !EqualSid(actual,sid) || !member) throw runtime_error("worker isolation not established");
    wcerr<<L"AppContainer "<<name<<L" pid="<<pi.dwProcessId<<L" "<<sidText<<endl;
    check(ResumeThread(thread.h)!=DWORD(-1),"resume");
    if(WaitForSingleObject(child.h,INFINITE)!=WAIT_OBJECT_0) throw runtime_error("worker wait failed");
    DWORD result=0;
    check(GetExitCodeProcess(child.h,&result),"worker exit");
    if(result) cerr<<"worker exit code "<<result<<endl;
    return static_cast<int>(result);
} catch(const exception& e) { cerr<<e.what()<<endl;return 125; }


#ifndef LAB_DIRECT
int wmain(int argc,wchar_t** argv) { return lab_launch(argc,argv); }
#endif
