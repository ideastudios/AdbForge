package com.adbforge.helper;

import android.content.Context;
import android.content.pm.ApplicationInfo;
import android.content.pm.ComponentInfo;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.os.Build;
import android.os.Looper;
import android.os.Process;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.File;
import java.lang.reflect.Field;
import java.lang.reflect.Modifier;
import java.nio.charset.StandardCharsets;

/**
 * 设备端应用信息 helper：由 PC 端 push 到 /data/local/tmp，经 app_process 以 shell 身份运行。
 *
 * 系统安装 APK 时已经解析过 manifest 并缓存在 PackageManagerService 里，这里直接向它要应用名等元数据，
 * 只把解析好的结果传回 PC，不必把整个 APK 拉回电脑。结果写到 stdout：首行哨兵，次行 JSON。
 *
 *   CLASSPATH=<jar> app_process /system/bin com.adbforge.helper.AppInfoHelper list [third|system|all]
 *   CLASSPATH=<jar> app_process /system/bin com.adbforge.helper.AppInfoHelper detail <package>
 *
 * 任何失败都把堆栈打到 stderr 并以非 0 退出，由 PC 端回退到拉 APK 本地解析。
 * 输出带 "repaired":true 表示走了补全 ActivityThread 的重试路径，用于排查个别机型的兼容问题。
 * 只直接调用 API 28 及以前的公开接口，23/24/28 新增的字段按 SDK_INT 守卫；由 build.ps1 以 --min-api 21 编成 dex。
 */
public final class AppInfoHelper {

    /** PC 端据此定位 JSON 行，跳过运行时可能混入 stdout 的告警。 */
    static final String SENTINEL = "#ADBForge-AppInfo/1";

    /** 进程没有真正的 Application，补的 ApplicationInfo 要求包名与 shell 的 uid 对应。 */
    private static final String SHELL_PACKAGE = "com.android.shell";

    private static Context sContext;
    private static Object sActivityThread;

    private AppInfoHelper() {
    }

    public static void main(String[] args) {
        try {
            emit(run(args, false));
            System.exit(0);
        } catch (Throwable first) {
            try {
                emit(run(args, true));
                System.exit(0);
            } catch (Throwable second) {
                System.err.println("# first attempt:");
                first.printStackTrace(System.err);
                System.err.println("# retry:");
                second.printStackTrace(System.err);
                System.exit(1);
            }
        }
    }

    private static String run(String[] args, boolean repair) throws Exception {
        PackageManager pm = openPackageManager(repair);
        String cmd = args.length > 0 ? args[0] : "list";
        String arg = args.length > 1 ? args[1] : "";

        JSONObject out = new JSONObject();
        out.put("sdk", Build.VERSION.SDK_INT);
        if (repair) out.put("repaired", true);
        if ("detail".equals(cmd)) {
            out.put("app", detail(pm, arg));
        } else {
            out.put("apps", list(pm, arg.length() == 0 ? "third" : arg));
        }
        return SENTINEL + "\n" + out.toString() + "\n";
    }

    // ==================== 入口：拿 PackageManager ====================

    private static PackageManager openPackageManager(boolean repair) throws Exception {
        if (sContext == null) {
            // app_process 的主线程没有 Looper，ActivityThread 初始化时需要
            if (Looper.myLooper() == null) {
                Looper.prepareMainLooper();
            }
            Class<?> at = Class.forName("android.app.ActivityThread");
            sActivityThread = at.getMethod("systemMain").invoke(null);
            if (sActivityThread == null) {
                throw new IllegalStateException("ActivityThread.systemMain() returned null");
            }
            sContext = (Context) at.getMethod("getSystemContext").invoke(sActivityThread);
            if (sContext == null) {
                throw new IllegalStateException("ActivityThread.getSystemContext() returned null");
            }
        }
        if (repair) {
            repairActivityThread();
        }
        PackageManager pm = sContext.getPackageManager();
        if (pm == null) {
            throw new IllegalStateException("package service not available");
        }
        return pm;
    }

    /**
     * app_process 起的进程没有走 bindApplication，ActivityThread 里这两处为空时，Android 12+ 的
     * PackageManager 调用会 NPE。首次调用失败后补上再重试；字段在某些版本不存在则跳过。
     */
    private static void repairActivityThread() {
        if (sActivityThread == null) return;
        Class<?> at = sActivityThread.getClass();
        try {
            // Android 12/13：ContextImpl 取 Application 的 Context 用的是这个静态字段
            Field appContext = at.getDeclaredField("mAppContext");
            if (Modifier.isStatic(appContext.getModifiers())) {
                appContext.setAccessible(true);
                if (appContext.get(null) == null) {
                    appContext.set(null, sContext);
                }
            }
        } catch (Throwable ignored) {
            // 版本差异或 Hidden API 限制，忽略
        }
        try {
            // 各版本通用：getOpPackageName() 读 mBoundApplication.appInfo
            Field boundField = at.getDeclaredField("mBoundApplication");
            boundField.setAccessible(true);
            Object bound = boundField.get(sActivityThread);
            if (bound == null) {
                bound = Class.forName("android.app.ActivityThread$AppBindData")
                        .getDeclaredConstructor().newInstance();
                boundField.set(sActivityThread, bound);
            }
            Field appInfoField = bound.getClass().getDeclaredField("appInfo");
            appInfoField.setAccessible(true);
            if (appInfoField.get(bound) == null) {
                ApplicationInfo info = new ApplicationInfo();
                info.packageName = SHELL_PACKAGE;
                // Android 12+ AppOps/AttributionSource 会校验包名与当前进程 UID 一致性
                info.uid = Process.myUid();
                appInfoField.set(bound, info);
            }
        } catch (Throwable ignored) {
            // 版本差异或 Hidden API 限制，忽略
        }
    }

    // ==================== 数据 ====================

    /** scope：third（默认，第三方）/ system（系统）/ all（两者都要）。 */
    private static JSONArray list(PackageManager pm, String scope) throws Exception {
        boolean all = "all".equals(scope);
        boolean wantSystem = "system".equals(scope);

        JSONArray arr = new JSONArray();
        for (PackageInfo pi : pm.getInstalledPackages(0)) {
            ApplicationInfo ai = pi.applicationInfo;
            if (ai == null) continue;
            boolean isSystem = (ai.flags & ApplicationInfo.FLAG_SYSTEM) != 0;
            if (!all && isSystem != wantSystem) continue;
            arr.put(new JSONObject()
                    .put("package", pi.packageName)
                    .put("label", labelOf(ai, pm))
                    .put("sourceDir", ai.sourceDir == null ? "" : ai.sourceDir)
                    .put("system", isSystem));
        }
        return arr;
    }

    /**
     * 分批查询 PackageInfo，避免大型应用（微信/GMS 等）单次 IPC 超过 Android Binder 1MB 上限触发 TransactionTooLargeException。
     */
    private static JSONObject detail(PackageManager pm, String pkg) throws Exception {
        PackageInfo base = pm.getPackageInfo(pkg, 0);
        ApplicationInfo ai = base.applicationInfo;

        String installer = null;
        try {
            installer = pm.getInstallerPackageName(pkg);
        } catch (Throwable ignored) {
            // 部分 ROM 或 API 30+ 权限限制下忽略安装来源失败
        }

        PackageInfo permInfo = safeGetPackageInfo(pm, pkg, PackageManager.GET_PERMISSIONS);
        PackageInfo actInfo = safeGetPackageInfo(pm, pkg, PackageManager.GET_ACTIVITIES);
        PackageInfo svcInfo = safeGetPackageInfo(pm, pkg, PackageManager.GET_SERVICES);
        PackageInfo rcvInfo = safeGetPackageInfo(pm, pkg, PackageManager.GET_RECEIVERS);
        PackageInfo prvInfo = safeGetPackageInfo(pm, pkg, PackageManager.GET_PROVIDERS);

        long apkSize = computeApkSize(ai);

        return new JSONObject()
                .put("package", base.packageName)
                .put("label", ai != null ? labelOf(ai, pm) : base.packageName)
                .put("sourceDir", ai == null || ai.sourceDir == null ? "" : ai.sourceDir)
                .put("system", ai != null && (ai.flags & ApplicationInfo.FLAG_SYSTEM) != 0)
                .put("versionName", base.versionName == null ? "" : base.versionName)
                .put("versionCode", Build.VERSION.SDK_INT >= 28
                        ? base.getLongVersionCode() : (long) base.versionCode)
                .put("minSdk", ai != null && Build.VERSION.SDK_INT >= 24 ? ai.minSdkVersion : -1)
                .put("targetSdk", ai != null && Build.VERSION.SDK_INT >= 23 ? ai.targetSdkVersion : -1)
                .put("apkSize", apkSize)
                .put("firstInstallTime", base.firstInstallTime)
                .put("lastUpdateTime", base.lastUpdateTime)
                .put("installer", installer == null ? JSONObject.NULL : installer)
                .put("flags", ai != null ? ai.flags : 0)
                .put("permissions", strings(permInfo != null ? permInfo.requestedPermissions : null))
                .put("activities", components(actInfo != null ? actInfo.activities : null))
                .put("services", components(svcInfo != null ? svcInfo.services : null))
                .put("receivers", components(rcvInfo != null ? rcvInfo.receivers : null))
                .put("providers", components(prvInfo != null ? prvInfo.providers : null));
    }

    private static PackageInfo safeGetPackageInfo(PackageManager pm, String pkg, int flag) {
        try {
            return pm.getPackageInfo(pkg, flag);
        } catch (Throwable ignored) {
            return null;
        }
    }

    /** 累加 base APK 与所有 Split APK 的文件大小。 */
    private static long computeApkSize(ApplicationInfo ai) {
        if (ai == null) return 0;
        long total = 0;
        if (ai.sourceDir != null) {
            total += new File(ai.sourceDir).length();
        }
        if (Build.VERSION.SDK_INT >= 21 && ai.splitSourceDirs != null) {
            for (String split : ai.splitSourceDirs) {
                if (split != null) {
                    total += new File(split).length();
                }
            }
        }
        return total;
    }

    /** 按系统当前语言解析应用名；单个应用的资源损坏不应拖垮整张列表。 */
    private static String labelOf(ApplicationInfo ai, PackageManager pm) {
        try {
            CharSequence cs = ai.loadLabel(pm);
            return cs == null ? ai.packageName : cs.toString().trim();
        } catch (Throwable t) {
            return ai.packageName;
        }
    }

    private static JSONArray strings(String[] values) throws Exception {
        JSONArray arr = new JSONArray();
        if (values != null) {
            for (String s : values) {
                arr.put(s == null ? "" : s);
            }
        }
        return arr;
    }

    private static JSONArray components(ComponentInfo[] infos) throws Exception {
        JSONArray arr = new JSONArray();
        if (infos != null) {
            for (ComponentInfo ci : infos) {
                arr.put(new JSONObject()
                        .put("name", ci.name == null ? "" : ci.name)
                        .put("exported", ci.exported));
            }
        }
        return arr;
    }

    /** 用原始字节写出，避开 stdout 的字符集与换行转换。 */
    private static void emit(String text) throws Exception {
        System.out.write(text.getBytes(StandardCharsets.UTF_8));
        System.out.flush();
    }
}
