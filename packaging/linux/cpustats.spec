Name:           cpustats
Version:        %{ver}
Release:        1
Summary:        CPU and GPU monitor for the darkFlash L280 case display
License:        Proprietary
URL:            https://github.com/atragate/cpustats
BuildArch:      x86_64
AutoReqProv:    no
# Libraries by soname: the package names differ between Fedora, RHEL and openSUSE, the sonames do not.
Requires:       libssl.so.3()(64bit), libfontconfig.so.1()(64bit), libX11.so.6()(64bit), libXrandr.so.2()(64bit)
Requires:       libXi.so.6()(64bit), libXcursor.so.1()(64bit), libICE.so.6()(64bit), libSM.so.6()(64bit)
Requires:       (libicuuc.so.80()(64bit) or libicuuc.so.79()(64bit) or libicuuc.so.78()(64bit) or libicuuc.so.77()(64bit) or libicuuc.so.76()(64bit) or libicuuc.so.75()(64bit) or libicuuc.so.74()(64bit) or libicuuc.so.73()(64bit) or libicuuc.so.72()(64bit) or libicuuc.so.71()(64bit) or libicuuc.so.70()(64bit) or libicuuc.so.69()(64bit) or libicuuc.so.68()(64bit) or libicuuc.so.67()(64bit) or libicuuc.so.66()(64bit) or libicuuc.so.65()(64bit) or libicuuc.so.64()(64bit) or libicuuc.so.63()(64bit) or libicuuc.so.62()(64bit) or libicuuc.so.61()(64bit) or libicuuc.so.60()(64bit))
Recommends:     pciutils
%global debug_package %{nil}
%global __strip /bin/true

%description
Desktop application for CPU and GPU temperature and usage monitoring,
with control of the built-in darkFlash L280 USB display.

%install
install -Dm755 %{exe} %{buildroot}/usr/bin/cpustats
install -Dm644 %{src}/cpustats.desktop %{buildroot}/usr/share/applications/cpustats.desktop
install -Dm644 %{src}/70-cpustats-l280.rules %{buildroot}/usr/lib/udev/rules.d/70-cpustats-l280.rules
install -Dm644 %{icon} %{buildroot}/usr/share/icons/hicolor/scalable/apps/cpustats.svg
%if "%{?adb}" != ""
install -d %{buildroot}/usr/lib/cpustats
cp -r %{adb} %{buildroot}/usr/lib/cpustats/platform-tools
%endif
%if "%{?apk}" != ""
install -Dm644 %{apk} %{buildroot}/usr/share/cpustats/phone/rigbeat-panel.apk
install -Dm644 %{apk}.version %{buildroot}/usr/share/cpustats/phone/rigbeat-panel.apk.version
%endif

%files
/usr/bin/cpustats
/usr/share/applications/cpustats.desktop
/usr/lib/udev/rules.d/70-cpustats-l280.rules
/usr/share/icons/hicolor/scalable/apps/cpustats.svg
/usr/share/cpustats
/usr/lib/cpustats

%pre
running=0
for proc in /proc/[0-9]*; do
    executable=$(readlink "$proc/exe" 2>/dev/null) || continue
    name=${executable##*/}
    name=${name% (deleted)}
    case "$name" in
        cpustats|CPUSTATS|CPUSTATS-v*-linux-x64|L280Studio|RigBeat)
            printf 'CPUSTATS setup found %s running (PID %s).\n' "$name" "${proc##*/}" >&2
            running=1
            ;;
    esac
done
if [ "$running" -eq 1 ]; then
    echo "Quit it from the system tray, or use 'kill PID' for the process shown above, then retry." >&2
    exit 1
fi

%preun
if [ "$1" -eq 0 ]; then
running=0
for proc in /proc/[0-9]*; do
    executable=$(readlink "$proc/exe" 2>/dev/null) || continue
    name=${executable##*/}
    name=${name% (deleted)}
    case "$name" in
        cpustats|CPUSTATS|CPUSTATS-v*-linux-x64|L280Studio|RigBeat)
            printf 'CPUSTATS setup found %s running (PID %s).\n' "$name" "${proc##*/}" >&2
            running=1
            ;;
    esac
done
if [ "$running" -eq 1 ]; then
    echo "Quit it from the system tray, or use 'kill PID' for the process shown above, then retry." >&2
    exit 1
fi
fi

%post
udevadm control --reload-rules >/dev/null 2>&1 || :
