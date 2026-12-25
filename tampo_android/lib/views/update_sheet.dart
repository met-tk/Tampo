import 'package:flutter/material.dart';
import '../services/update_service.dart';

class UpdateSheet extends StatelessWidget {
  const UpdateSheet({super.key});

  static Future<void> show(BuildContext context) {
    return showModalBottomSheet(
      context: context,
      isScrollControlled: true,
      backgroundColor: Colors.transparent,
      builder: (_) => const UpdateSheet(),
    );
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final service = UpdateService.instance;

    return ValueListenableBuilder<UpdateState>(
      valueListenable: service.stateNotifier,
      builder: (context, state, _) {
        final info = state.update;
        if (info == null) {
          return const SizedBox.shrink();
        }
        final busy = state.isUpdating;
        final lines = UpdateService.parseReleaseNotesLines(info.notes, info.latestVersion);

        String progressText = '';
        if (state.phase == 'downloading') {
          final pct = state.percent != null ? ' ${state.percent}%' : '';
          final size = state.totalBytes > 0
              ? '${UpdateService.formatSize(state.receivedBytes)} / ${UpdateService.formatSize(state.totalBytes)}'
              : UpdateService.formatSize(state.receivedBytes);
          final speed = state.speedBps > 0 ? ' (${UpdateService.formatSize(state.speedBps)}/s)' : '';
          progressText = '正在下载 APK$pct · $size$speed';
        } else if (state.phase == 'verifying') {
          progressText = '正在校验 SHA-256 与签名完整性...';
        } else if (state.phase == 'installing') {
          progressText = '正在打开系统安装程序...';
        }

        return PopScope(
          canPop: !busy,
          child: Container(
            constraints: BoxConstraints(maxHeight: MediaQuery.of(context).size.height * 0.78),
            decoration: BoxDecoration(
              color: theme.scaffoldBackgroundColor,
              borderRadius: const BorderRadius.vertical(top: Radius.circular(16)),
              border: Border.all(color: theme.colorScheme.outline),
            ),
            child: SafeArea(
              top: false,
              child: Padding(
                padding: const EdgeInsets.fromLTRB(18, 12, 18, 16),
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    Row(
                      children: [
                        Icon(
                          busy ? Icons.sync_rounded : Icons.download_rounded,
                          size: 20,
                          color: theme.colorScheme.primary,
                        ),
                        const SizedBox(width: 10),
                        Expanded(
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            children: [
                              const Text(
                                '发现新版本',
                                style: TextStyle(fontSize: 16, fontWeight: FontWeight.w700),
                              ),
                              const SizedBox(height: 2),
                              Text(
                                'v${info.currentVersion} -> v${info.latestVersion}${info.assetSize > 0 ? ' · ${UpdateService.formatSize(info.assetSize)}' : ''}',
                                style: TextStyle(fontSize: 12, color: theme.hintColor),
                              ),
                            ],
                          ),
                        ),
                        Semantics(
                          label: '关闭',
                          button: true,
                          child: IconButton(
                            icon: const Icon(Icons.close, size: 20),
                            tooltip: '关闭',
                            onPressed: busy ? null : () => Navigator.pop(context),
                          ),
                        ),
                      ],
                    ),
                    const SizedBox(height: 10),
                    const Divider(height: 1),
                    const SizedBox(height: 12),
                    Flexible(
                      child: Container(
                        padding: const EdgeInsets.all(12),
                        decoration: BoxDecoration(
                          color: theme.cardTheme.color,
                          borderRadius: BorderRadius.circular(10),
                          border: Border.all(color: theme.colorScheme.outline),
                        ),
                        child: SingleChildScrollView(
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            children: lines
                                .map((line) => Padding(
                                      padding: const EdgeInsets.only(bottom: 6),
                                      child: Text(
                                        line,
                                        style: const TextStyle(fontSize: 13, height: 1.45),
                                      ),
                                    ))
                                .toList(),
                          ),
                        ),
                      ),
                    ),
                    const SizedBox(height: 12),
                    if (!busy)
                      Text(
                        state.readyToInstall
                            ? '安装包已通过校验，点击右下角图标继续安装。'
                            : '下载并校验 SHA-256 与签名后，请在系统提示中确认安装。',
                        style: TextStyle(fontSize: 11.5, color: theme.hintColor),
                      ),
                    if (busy) ...[
                      ClipRRect(
                        borderRadius: BorderRadius.circular(4),
                        child: LinearProgressIndicator(
                          minHeight: 6,
                          value: state.phase == 'downloading' && state.percent != null
                              ? (state.percent! / 100.0).clamp(0.0, 1.0)
                              : null,
                        ),
                      ),
                      const SizedBox(height: 6),
                      Text(
                        progressText,
                        style: TextStyle(fontSize: 12, color: theme.hintColor),
                      ),
                    ],
                    if (state.phase == 'error' && state.error.isNotEmpty) ...[
                      const SizedBox(height: 8),
                      Container(
                        padding: const EdgeInsets.all(10),
                        decoration: BoxDecoration(
                          borderRadius: BorderRadius.circular(8),
                          border: Border.all(color: Colors.red.shade400),
                        ),
                        child: Text(
                          UpdateService.formatFriendlyError(state.error),
                          style: TextStyle(fontSize: 12, color: Colors.red.shade400),
                        ),
                      ),
                    ],
                    const SizedBox(height: 14),
                    Row(
                      children: [
                        _buildIconChip(
                          context: context,
                          icon: Icons.open_in_new,
                          tooltip: '在浏览器查看发布页',
                          onPressed: () => service.openReleaseUrl(info.releaseUrl),
                        ),
                        const SizedBox(width: 10),
                        _buildIconChip(
                          context: context,
                          icon: Icons.visibility_off_outlined,
                          tooltip: '忽略此版本',
                          onPressed: busy
                              ? null
                              : () async {
                                  await service.ignoreVersion(info.latestVersion);
                                  if (context.mounted) Navigator.pop(context);
                                },
                        ),
                        const Spacer(),
                        if (state.phase == 'downloading' || state.phase == 'verifying')
                          _buildIconChip(
                            context: context,
                            icon: Icons.stop_rounded,
                            tooltip: state.phase == 'verifying' ? '取消校验' : '取消下载',
                            filled: true,
                            danger: true,
                            onPressed: () => service.cancelUpdate(),
                          )
                        else
                          _buildIconChip(
                            context: context,
                            icon: state.readyToInstall
                                ? Icons.install_mobile_rounded
                                : Icons.download_rounded,
                            tooltip: state.readyToInstall
                                ? '继续安装'
                                : (state.phase == 'error' ? '重试更新' : '立即更新'),
                            filled: true,
                            onPressed: busy ? null : () => service.startUpdate(),
                          ),
                      ],
                    ),
                  ],
                ),
              ),
            ),
          ),
        );
      },
    );
  }

  Widget _buildIconChip({
    required BuildContext context,
    required IconData icon,
    required String tooltip,
    required VoidCallback? onPressed,
    bool filled = false,
    bool danger = false,
  }) {
    final theme = Theme.of(context);
    final bgColor = filled
        ? (danger ? Colors.red.shade600 : theme.colorScheme.primary)
        : Colors.transparent;
    final fgColor = filled
        ? (danger ? Colors.white : theme.colorScheme.onPrimary)
        : theme.colorScheme.onSurface;
    return Semantics(
      label: tooltip,
      button: true,
      child: Material(
        color: onPressed == null ? bgColor.withValues(alpha: 0.45) : bgColor,
        borderRadius: BorderRadius.circular(10),
        child: InkWell(
          borderRadius: BorderRadius.circular(10),
          onTap: onPressed,
          child: Container(
            width: 44,
            height: 40,
            decoration: BoxDecoration(
              borderRadius: BorderRadius.circular(10),
              border: filled ? null : Border.all(color: theme.colorScheme.outline),
            ),
            child: Tooltip(
              message: tooltip,
              child: Icon(icon, size: 20, color: onPressed == null ? fgColor.withValues(alpha: 0.5) : fgColor),
            ),
          ),
        ),
      ),
    );
  }
}
