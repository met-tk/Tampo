import 'package:flutter/material.dart';
import 'services/event_service.dart';
import 'theme/app_theme.dart';
import 'views/words_page.dart';
import 'views/study_page.dart';
import 'views/today_page.dart';
import 'views/import_sync_page.dart';

import 'services/theme_service.dart';
import 'services/tts_service.dart';
import 'services/db_service.dart';
import 'services/fsrs_engine.dart';
import 'services/sync_service.dart';
import 'services/update_service.dart';

void main() async {
  WidgetsFlutterBinding.ensureInitialized();
  await ThemeService.instance.init();
  await TtsService.instance.init();
  await SyncService.instance.init();
  await UpdateService.instance.init();
  final savedRollover = await DatabaseService.instance.getSetting('day_rollover_hour');
  FsrsEngine.dayRolloverHour = (int.tryParse(savedRollover ?? '') ?? 4).clamp(0, 6);

  runApp(const TampoApp());
}

class TampoApp extends StatelessWidget {
  const TampoApp({super.key});

  @override
  Widget build(BuildContext context) {
    return ValueListenableBuilder<ThemeMode>(
      valueListenable: ThemeService.instance.themeModeNotifier,
      builder: (context, themeMode, _) {
        return MaterialApp(
          title: 'Tampo',
          debugShowCheckedModeBanner: false,
          theme: AppTheme.lightTheme,
          darkTheme: AppTheme.darkTheme,
          themeMode: themeMode,
          home: const MainPage(),
        );
      },
    );
  }
}

class MainPage extends StatefulWidget {
  const MainPage({super.key});

  @override
  State<MainPage> createState() => _MainPageState();
}

class _MainPageState extends State<MainPage> with WidgetsBindingObserver {
  int _currentIndex = 0;

  final List<Widget> _pages = const [
    WordsPage(),
    StudyPage(),
    TodayPage(),
    ImportSyncPage(),
  ];

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    // 应用冷启动后延时调度一次后台静默同步
    WidgetsBinding.instance.addPostFrameCallback((_) {
      Future.delayed(const Duration(milliseconds: 600), () {
        SyncService.instance.checkAndPerformAutoSync();
      });
    });
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    super.dispose();
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) {
      DataEventService.instance.notify('app_resumed');
      SyncService.instance.ensureSseConnected();
      SyncService.instance.checkAndPerformAutoSync();
      UpdateService.instance.checkIfDueOnResume();
    } else if (state == AppLifecycleState.paused || state == AppLifecycleState.detached) {
      TtsService.instance.handleExitCleanup();
    }
  }

  @override
  Widget build(BuildContext context) {
    return Scaffold(
      body: IndexedStack(
        index: _currentIndex,
        children: _pages,
      ),
      bottomNavigationBar: BottomNavigationBar(
        currentIndex: _currentIndex,
        onTap: (idx) {
          if (idx == _currentIndex) return;
          setState(() => _currentIndex = idx);
        },
        items: [
          const BottomNavigationBarItem(
            icon: Icon(Icons.menu_book_outlined),
            activeIcon: Icon(Icons.menu_book),
            label: '词库',
          ),
          const BottomNavigationBarItem(
            icon: Icon(Icons.school_outlined),
            activeIcon: Icon(Icons.school),
            label: '学习',
          ),
          const BottomNavigationBarItem(
            icon: Icon(Icons.today_outlined),
            activeIcon: Icon(Icons.today),
            label: '今日',
          ),
          BottomNavigationBarItem(
            icon: ValueListenableBuilder<UpdateState>(
              valueListenable: UpdateService.instance.stateNotifier,
              builder: (context, _, _) {
                final showDot = UpdateService.instance.hasUnignoredUpdate;
                return Stack(
                  clipBehavior: Clip.none,
                  children: [
                    const Icon(Icons.sync_alt_outlined),
                    if (showDot)
                      Positioned(
                        right: -3,
                        top: -2,
                        child: Container(
                          width: 7,
                          height: 7,
                          decoration: BoxDecoration(
                            color: Theme.of(context).colorScheme.primary,
                            shape: BoxShape.circle,
                          ),
                        ),
                      ),
                  ],
                );
              },
            ),
            activeIcon: const Icon(Icons.sync_alt),
            label: '导入/同步',
          ),
        ],
      ),
    );
  }
}
